using System.Diagnostics;
using System.Runtime.InteropServices;
using SharpGen.Runtime;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace MoliRec;

/// <summary>
/// 兼容模式采集后端：DXGI Desktop Duplication（IDXGIOutputDuplication）。
/// 不注入游戏、无管理员/反作弊风险；支持整块显示器（整屏/区域录制），不支持窗口录制，不绘制鼠标指针。
/// 对部分游戏的全屏独占画面可能有效（取决于显卡驱动、显示模式和是否多屏），因此作为可选后端。
///
/// 可靠性约束（v0.1.0 2026-12-26 修复）：
/// - D3D11 设备/上下文只在采集线程上使用（获取帧、CopyResource、Map、逐行拷贝全部在同一条线程完成），
///   拷到共享托管的缓冲区后由写出线程读取 —— 避免两个线程交替使用同一 ImmediateContext 时，
///   驱动里的 Map / ReleaseFrame 互相卡死（曾导致画面冻结、音画错位、结束录制时界面假死）；
/// - 写出线程 TryGrabFrame 只在共享锁内做一次内存拷贝，绝不调用 D3D/DXGI；
/// - 采集线程重建会话时不持锁做 D3D/DXGI 创建，失败两次自动降级到 WGC；
/// - Dispose 只发停止信号并有限等待采集线程退出，不会无限等锁，避免结束录制时界面假死。
/// </summary>
public sealed class DxgiDupCapturer : IFrameCapturer
{
    private sealed class DupSession
    {
        public ID3D11Device Device = null!;
        public ID3D11DeviceContext Context = null!;
        public IDXGIOutputDuplication Dup = null!;
        public ID3D11Texture2D? Latest;
        public ID3D11Texture2D? Staging;
        public int TexW, TexH;
        public Format TexFormat = Format.Unknown;
    }

    public static Action<string>? Diag;
    public static long LastPublishTick;
    public static double PresentAgeAvgMs, PresentAgeMaxMs, ProcAvgMs, ProcMaxMs;
    private static long _paSumUs, _paMaxUs, _prSumUs, _prMaxUs, _paCnt;
    private static void D(string msg) { try { Diag?.Invoke(msg); } catch { } }

    private readonly object _lock = new();
    private DupSession? _sess;
    private byte[]? _readyBuf;   // 最新一帧（裁剪后的 BGRA），受 _lock 保护
    private byte[]? _workBuf;    // 采集线程独占的拷贝缓冲
    private byte[]? _spareBuf;   // 空闲缓冲（零拷贝交换用）
    private bool _hasNew;
    private bool _everCopied;

    private volatile bool _running;
    private Thread? _thread;
    private MonitorInfo? _monitor;
    private IntRect? _startCrop;
    private bool _startCursor;
    private int _cropX, _cropY, _cropW, _cropH;
    private int _lostRequested;
    private int _reinitFailures;

    // 设备不可用时的安全兜底：自动切换到 WGC 继续录
    private WgcCapturer? _fallback;
    private volatile bool _useFallback;

    public int OutputWidth => _cropW;
    public int OutputHeight => _cropH;
    public bool FellBackToWgc => _fallback != null;

    public void Start(MonitorInfo? monitor, IntPtr windowHwnd, IntRect? crop, bool captureCursor)
    {
        if (windowHwnd != IntPtr.Zero) throw new NotSupportedException("DXGI desktop duplication does not support window capture");
        if (monitor == null) throw new ArgumentNullException(nameof(monitor));
        _monitor = monitor;
        _startCrop = crop;
        _startCursor = captureCursor;

        _paSumUs = _paMaxUs = _prSumUs = _prMaxUs = _paCnt = 0;
        PresentAgeAvgMs = PresentAgeMaxMs = ProcAvgMs = ProcMaxMs = 0;
        var sess = CreateSession(monitor, out string err);
        D("dxgi CreateSession " + (sess != null ? "ok" : "fail: " + err));
        if (sess == null) throw new InvalidOperationException("DXGI Desktop Duplication init failed: " + err);
        _sess = sess;
        ComputeCrop(sess.TexW, sess.TexH);
        if (_cropW <= 0 || _cropH <= 0)
        {
            ReleaseSession(sess);
            _sess = null;
            throw new InvalidOperationException("Invalid capture size");
        }

        // 先同步拿第一帧，避免开头少写若干帧（画面滞后于声音）
        PrimeFirstFrame(sess);

        _running = true;
        _thread = new Thread(CaptureLoop) { IsBackground = true, Name = "MoliRec-DxgiDup" };
        _thread.Start();
    }

    private void ComputeCrop(int srcW, int srcH)
    {
        var monitor = _monitor!;
        var crop = _startCrop;
        if (crop is { IsValid: true } r)
        {
            int rx = r.X - monitor.Bounds.X;
            int ry = r.Y - monitor.Bounds.Y;
            rx = Math.Clamp(rx, 0, srcW - 2);
            ry = Math.Clamp(ry, 0, srcH - 2);
            _cropX = rx & ~1;
            _cropY = ry & ~1;
            _cropW = Math.Clamp(r.W, 2, srcW - _cropX) & ~1;
            _cropH = Math.Clamp(r.H, 2, srcH - _cropY) & ~1;
        }
        else
        {
            _cropX = 0; _cropY = 0;
            _cropW = srcW & ~1;
            _cropH = srcH & ~1;
        }
    }

    /// <summary>创建一套独立的 DXGI/D3D 会话（不触碰共享字段、不持锁，失败时自行释放已建对象）。</summary>
    private DupSession? CreateSession(MonitorInfo monitor, out string err)
    {
        err = "";
        ID3D11Device? device = null;
        ID3D11DeviceContext? context = null;
        IDXGIOutputDuplication? dup = null;
        try
        {
            using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            IDXGIOutput? foundOutput = null;
            for (uint ai = 0; ; ai++)
            {
                var r = factory.EnumAdapters1(ai, out var adapter);
                if (r.Failure || adapter == null) break;
                bool matched = false;
                for (uint oi = 0; ; oi++)
                {
                    var ro = adapter.EnumOutputs(oi, out var output);
                    if (ro.Failure || output == null) break;
                    var odesc = output.Description;
                    if (string.Equals(odesc.DeviceName, monitor.DeviceName, StringComparison.OrdinalIgnoreCase))
                    {
                        foundOutput = output; matched = true;
                        break;
                    }
                    output.Dispose();
                }
                adapter.Dispose();
                if (matched) break;
            }
            if (foundOutput == null)
            {
                err = "output not found for " + monitor.DeviceName;
                return null;
            }

            using (foundOutput)
            {
                try
                {
                    Result dr = D3D11.D3D11CreateDevice(null, DriverType.Hardware, DeviceCreationFlags.BgraSupport,
                        new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0 }, out device, out _, out context);
                    if (dr.Failure || device == null || context == null)
                    {
                        err = "D3D11CreateDevice failed: " + dr.Code.ToString("X8");
                        return null;
                    }
                }
                catch (Exception ex) { err = "D3D11CreateDevice: " + ex.Message; return null; }

                try
                {
                    using var output1 = foundOutput.QueryInterface<IDXGIOutput1>();
                    dup = output1.DuplicateOutput(device);
                }
                catch (Exception ex) { err = "DuplicateOutput: " + ex.Message; return null; }
                if (dup == null) { err = "DuplicateOutput returned null"; return null; }
            }

            var d = dup.Description;
            if (d.Rotation != ModeRotation.Identity && d.Rotation != ModeRotation.Unspecified)
            {
                err = "rotated display not supported (" + d.Rotation + ")";
                return null;
            }
            int srcW = (int)d.ModeDescription.Width;
            int srcH = (int)d.ModeDescription.Height;
            if (srcW <= 0 || srcH <= 0)
            {
                srcW = monitor.Bounds.W;
                srcH = monitor.Bounds.H;
            }

            var s = new DupSession
            {
                Device = device,
                Context = context,
                Dup = dup,
                TexW = srcW,
                TexH = srcH,
                TexFormat = Format.B8G8R8A8_UNorm,
            };
            if (!EnsureTextures(s, srcW, srcH, Format.B8G8R8A8_UNorm, out err))
            {
                try { dup.Dispose(); } catch { }
                try { context.Dispose(); } catch { }
                try { device.Dispose(); } catch { }
                return null;
            }
            device = null; context = null; dup = null;
            return s;
        }
        catch (Exception ex) { err = ex.Message; return null; }
        finally
        {
            try { dup?.Dispose(); } catch { }
            try { context?.Dispose(); } catch { }
            try { device?.Dispose(); } catch { }
        }
    }

    /// <summary>保证中转/暂存纹理与当前桌面帧的分辨率、格式一致（独占全屏切换分辨率时会变化）。</summary>
    private static bool EnsureTextures(DupSession s, int w, int h, Format fmt, out string err)
    {
        err = "";
        if (s.Latest != null && s.Staging != null && s.TexW == w && s.TexH == h && s.TexFormat == fmt)
            return true;
        if (w <= 0 || h <= 0) { err = "invalid texture size"; return false; }
        ID3D11Texture2D? latest = null, staging = null;
        try
        {
            var desc = new Texture2DDescription
            {
                Width = (uint)w,
                Height = (uint)h,
                MipLevels = 1,
                ArraySize = 1,
                Format = fmt,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.None,
                CPUAccessFlags = CpuAccessFlags.None,
                MiscFlags = ResourceOptionFlags.None,
            };
            latest = s.Device.CreateTexture2D(desc);
            desc.Usage = ResourceUsage.Staging;
            desc.CPUAccessFlags = CpuAccessFlags.Read;
            staging = s.Device.CreateTexture2D(desc);

            try { s.Latest?.Dispose(); } catch { }
            try { s.Staging?.Dispose(); } catch { }
            s.Latest = latest;
            s.Staging = staging;
            s.TexW = w; s.TexH = h; s.TexFormat = fmt;
            return true;
        }
        catch (Exception ex)
        {
            try { staging?.Dispose(); } catch { }
            try { latest?.Dispose(); } catch { }
            err = "CreateTexture2D: " + ex.Message;
            return false;
        }
    }

    private static void ReleaseSession(DupSession? s)
    {
        if (s == null) return;
        try { s.Dup?.Dispose(); } catch { }
        try { s.Latest?.Dispose(); } catch { }
        try { s.Staging?.Dispose(); } catch { }
        try { s.Context?.Dispose(); } catch { }
        try { s.Device?.Dispose(); } catch { }
    }

    private void PrimeFirstFrame(DupSession s)
    {
        IDXGIResource? res = null;
        try
        {
            var hr = s.Dup.AcquireNextFrame(500, out _, out res);
            D($"dxgi prime hr={hr.Code:X8} res={(res != null)}");
            if (!hr.Success || res == null) return;
            try
            {
                CaptureFrame(s, res, publishAlways: true);
            }
            finally
            {
                try { res.Dispose(); } catch { }
                res = null;
                try { s.Dup.ReleaseFrame(); } catch { }
            }
        }
        catch (Exception ex) { D("dxgi prime exception: " + ex.Message); }
        finally
        {
            try { res?.Dispose(); } catch { }
        }
    }

    /// <summary>
    /// 采集线程专用：把已获取的桌面帧拷到本线程独占的托管缓冲区，再与写出线程读取的 _readyBuf 交换。
    /// 整个 D3D11 流程（CopyResource / Map / 行拷贝 / Unmap）都在采集线程完成。
    /// </summary>
    private void CaptureFrame(DupSession s, IDXGIResource res, bool publishAlways = false)
    {
        using var tex = res.QueryInterface<ID3D11Texture2D>();
        var td = tex.Description;
        int tw = (int)td.Width, th = (int)td.Height;
        if (tw <= 0 || th <= 0) return;
        if (!EnsureTextures(s, tw, th, td.Format, out string terr))
        {
            D("dxgi EnsureTextures failed: " + terr);
            return;
        }

        s.Context.CopyResource(s.Latest!, tex);
        s.Context.CopyResource(s.Staging!, s.Latest!);
        MappedSubresource mapped;
        try
        {
            mapped = s.Context.Map(s.Staging!, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        }
        catch (SharpGenException ex)
        {
            // 设备被移除/驱动重置：交给主循环重建
            Interlocked.Exchange(ref _lostRequested, 1);
            D($"dxgi Map failed 0x{ex.HResult:X8}");
            return;
        }

        int frameBytes = _cropW * _cropH * 4;
        byte[] work;
        lock (_lock)
        {
            work = _workBuf ?? _spareBuf ?? new byte[frameBytes];
            _workBuf = null;
            _spareBuf = null;
            if (work.Length != frameBytes) work = new byte[frameBytes];
        }

        try
        {
            int rowBytes = _cropW * 4;
            int pitch = (int)mapped.RowPitch;
            unsafe
            {
                byte* srcBase = (byte*)mapped.DataPointer;
                fixed (byte* dstBase = work)
                {
                    if (srcBase == null || pitch <= 0)
                    {
                        new Span<byte>(dstBase, frameBytes).Clear();
                    }
                    else
                    {
                        for (int row = 0; row < _cropH; row++)
                        {
                            byte* dst = dstBase + (long)row * rowBytes;
                            int sy = _cropY + row;
                            if (sy >= th || _cropX >= tw)
                            {
                                new Span<byte>(dst, rowBytes).Clear();
                                continue;
                            }
                            int copyW = Math.Min(_cropW, tw - _cropX);
                            if (copyW > 0)
                            {
                                byte* src = srcBase + (long)sy * pitch + (long)_cropX * 4;
                                long cb = (long)copyW * 4;
                                Buffer.MemoryCopy(src, dst, rowBytes, cb);
                            }
                            if (copyW < _cropW)
                                new Span<byte>(dst + (long)copyW * 4, (_cropW - copyW) * 4).Clear();
                        }
                    }
                }
            }
        }
        finally
        {
            try { s.Context.Unmap(s.Staging!, 0); } catch { }
        }

        lock (_lock)
        {
            if (publishAlways || (_running && !_useFallback && ReferenceEquals(_sess, s)))
            {
                var old = _readyBuf;
                _readyBuf = work;
                _hasNew = true;
                _everCopied = true;
                LastPublishTick = global::System.Diagnostics.Stopwatch.GetTimestamp();
                if (old != null)
                {
                    if (_workBuf == null) _workBuf = old;
                    else if (_spareBuf == null) _spareBuf = old;
                }
            }
            else
            {
                if (_workBuf == null) _workBuf = work;
                else if (_spareBuf == null) _spareBuf = work;
            }
        }
    }

    private void CaptureLoop()
    {
        try
        {
            while (_running)
            {
                if (_useFallback) { Thread.Sleep(50); continue; }
                if (Interlocked.Exchange(ref _lostRequested, 0) == 1) DropSession();

                DupSession? s;
                lock (_lock) s = _sess;
                if (s == null)
                {
                    Thread.Sleep(150);
                    if (!_running) break;
                    ReinitOrFallback();
                    continue;
                }

                IDXGIResource? res = null;
                try
                {
                    var hr = s.Dup.AcquireNextFrame(16, out var info, out res);
                    if (hr.Success)
                    {
                        long tAcq = global::System.Diagnostics.Stopwatch.GetTimestamp();
                        try
                        {
                            if (res != null && (info.LastPresentTime != 0 || !_everCopied))
                            {
                                if (info.LastPresentTime != 0)
                                {
                                    long ageTicks = tAcq - (long)info.LastPresentTime;
                                    double ageUs = ageTicks * 1000000.0 / global::System.Diagnostics.Stopwatch.Frequency;
                                    if (ageUs < 0) ageUs = 0;
                                    _paSumUs += (long)ageUs; if (ageUs > _paMaxUs) _paMaxUs = (long)ageUs;
                                }
                                CaptureFrame(s, res);
                                double prUs = (global::System.Diagnostics.Stopwatch.GetTimestamp() - tAcq) * 1000000.0 / global::System.Diagnostics.Stopwatch.Frequency;
                                _prSumUs += (long)prUs; if (prUs > _prMaxUs) _prMaxUs = (long)prUs;
                                _paCnt++;
                                PresentAgeAvgMs = _paCnt > 0 ? _paSumUs / 1000.0 / _paCnt : 0;
                                PresentAgeMaxMs = _paMaxUs / 1000.0;
                                ProcAvgMs = _paCnt > 0 ? _prSumUs / 1000.0 / _paCnt : 0;
                                ProcMaxMs = _prMaxUs / 1000.0;
                            }
                        }
                        finally
                        {
                            try { res?.Dispose(); } catch { }
                            res = null;
                            try { s.Dup.ReleaseFrame(); } catch { }
                        }
                    }
                    else if (hr.Code == Vortice.DXGI.ResultCode.WaitTimeout.Code)
                    {
                        // 桌面没有变化
                    }
                    else
                    {
                        DropSession();
                    }
                }
                catch (Exception ex)
                {
                    D("dxgi capture exception: " + ex.GetType().Name + " 0x" + ex.HResult.ToString("X8") + " " + ex.Message);
                    try { res?.Dispose(); } catch { }
                    DropSession();
                    Thread.Sleep(50);
                }
            }
        }
        finally
        {
            DupSession? old;
            lock (_lock)
            {
                old = _sess;
                _sess = null;
                _hasNew = false;
                _readyBuf = null;
                _workBuf = null;
                _spareBuf = null;
            }
            ReleaseSession(old);
        }
    }

    /// <summary>丢弃当前会话，等待下一次重建（不持锁做释放）。</summary>
    private void DropSession()
    {
        DupSession? old;
        lock (_lock)
        {
            old = _sess;
            _sess = null;
            _hasNew = false;
            _readyBuf = null;
            _workBuf = null;
            _spareBuf = null;
        }
        ReleaseSession(old);
    }

    /// <summary>在采集线程上重建会话；连续失败则安全降级到 WGC。</summary>
    private void ReinitOrFallback()
    {
        if (!_running || _useFallback) return;
        var ns = CreateSession(_monitor!, out string err);
        if (ns != null)
        {
            DupSession? old;
            lock (_lock)
            {
                old = _sess;
                _sess = ns;
                _hasNew = false;
            }
            ReleaseSession(old);
            D("dxgi reinit ok " + ns.TexW + "x" + ns.TexH);
            _reinitFailures = 0;
            return;
        }

        D("dxgi reinit fail " + _reinitFailures + ": " + err);
        _reinitFailures++;
        if (_reinitFailures >= 2 && _fallback == null && _running)
        {
            // 两次重建都失败：切到标准 WGC，保证成片完整（即使失败也继续尝试 DXGI）
            try
            {
                var wgc = new WgcCapturer();
                wgc.Start(_monitor, IntPtr.Zero, _startCrop, _startCursor);
                if (_running && _fallback == null)
                {
                    _fallback = wgc;
                    _useFallback = true;
                }
                else
                {
                    try { wgc.Dispose(); } catch { }
                }
            }
            catch
            {
                // 连 WGC 都起不来：保持重试 DXGI，WriterLoop 会复用上一帧并触发断流检测
            }
        }
    }

    public bool TryGrabFrame(ref byte[] dest)
    {
        var fb = _fallback;
        if (fb != null) return fb.TryGrabFrame(ref dest);

        // 零拷贝：直接交换缓冲引用（不调用 D3D/DXGI，也不做 16MB 内存拷贝），写出线程开销降到纳秒级。
        if (!Monitor.TryEnter(_lock, 20)) return false;
        try
        {
            var ready = _readyBuf;
            if (ready == null || !_hasNew || ready.Length != dest.Length) return false;
            var old = dest;
            dest = ready;
            _readyBuf = null;
            _hasNew = false;
            if (_workBuf == null) _workBuf = old;
            else if (_spareBuf == null) _spareBuf = old;
            return true;
        }
        finally
        {
            Monitor.Exit(_lock);
        }
    }

    public void Dispose()
    {
        _running = false;
        var th = _thread;
        _thread = null;
        if (th != null)
        {
            try { th.Join(1200); } catch { }
        }

        var fb = _fallback;
        _fallback = null;
        try { fb?.Dispose(); } catch { }

        if (th == null || !th.IsAlive)
        {
            // 采集线程已退出（或在 finally 里完成释放）：正常清理
            DupSession? old = null;
            if (Monitor.TryEnter(_lock, 800))
            {
                try
                {
                    old = _sess;
                    _sess = null;
                    _hasNew = false;
                    _readyBuf = null;
                    _workBuf = null;
                    _spareBuf = null;
                }
                finally { Monitor.Exit(_lock); }
            }
            ReleaseSession(old);
        }
        // 线程仍卡在驱动调用中：不阻塞调用方（尤其是 UI 线程），由后台线程自然结束或随进程退出回收。
    }
}

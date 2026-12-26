using System.Runtime.InteropServices;
using SharpGen.Runtime;
using WinRT;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Foundation;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;

namespace MoliRec;

/// <summary>
/// 基于 Windows.Graphics.Capture 的采集器：支持整块显示器、窗口，以及从显示器画面中裁剪区域。
/// 帧由捕获线程拷贝到内部 GPU 纹理，写出线程按固定帧率调用 TryGrabFrame 取走 BGRA 像素。
/// </summary>
public sealed class WgcCapturer : IFrameCapturer
{
    [ComImport, Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IGraphicsCaptureItemInterop
    {
        [PreserveSig] int CreateForWindow(IntPtr window, ref Guid iid, out IntPtr result);
        [PreserveSig] int CreateForMonitor(IntPtr monitor, ref Guid iid, out IntPtr result);
    }

    [ComImport, Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDirect3DDxgiInterfaceAccess
    {
        [PreserveSig] int GetInterface(ref Guid iid, out IntPtr ppv);
    }

    [DllImport("d3d11.dll")]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr graphicsDevice);

    [DllImport("combase.dll", CharSet = CharSet.Unicode)]
    private static extern int WindowsCreateString(string sourceString, int length, out IntPtr hstring);

    [DllImport("combase.dll")]
    private static extern int WindowsDeleteString(IntPtr hstring);

    [DllImport("combase.dll")]
    private static extern int RoGetActivationFactory(IntPtr activatableClassId, ref Guid iid, out IntPtr factory);

    private static T CreateItem<T>(Func<IGraphicsCaptureItemInterop, Guid, (int hr, IntPtr ptr)> create)
    {
        var str = "Windows.Graphics.Capture.GraphicsCaptureItem";
        int hr = WindowsCreateString(str, str.Length, out var hstr);
        if (hr != 0) throw new COMException("WindowsCreateString failed", hr);
        try
        {
            var iid = typeof(IGraphicsCaptureItemInterop).GUID;
            hr = RoGetActivationFactory(hstr, ref iid, out var factoryPtr);
            if (hr != 0) throw new COMException("RoGetActivationFactory failed", hr);
            try
            {
                var interop = (IGraphicsCaptureItemInterop)Marshal.GetObjectForIUnknown(factoryPtr);
                var (hr2, ptr) = create(interop, new Guid("79C3F95B-31F7-4EC2-A464-632EF5D30760"));
                if (hr2 != 0) throw new COMException("Create capture item failed", hr2);
                try
                {
                    return (T)typeof(T).GetMethod("FromAbi", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)!.Invoke(null, new object[] { ptr })!;
                }
                finally { Marshal.Release(ptr); }
            }
            finally { Marshal.Release(factoryPtr); }
        }
        finally { WindowsDeleteString(hstr); }
    }

    public static GraphicsCaptureItem CreateItemForMonitor(IntPtr hmon)
    {
        return CreateItem<GraphicsCaptureItem>((interop, iid) =>
        {
            var hr = interop.CreateForMonitor(hmon, ref iid, out var ptr);
            return (hr, ptr);
        });
    }

    public static GraphicsCaptureItem CreateItemForWindow(IntPtr hwnd)
    {
        return CreateItem<GraphicsCaptureItem>((interop, iid) =>
        {
            var hr = interop.CreateForWindow(hwnd, ref iid, out var ptr);
            return (hr, ptr);
        });
    }

    private readonly object _lock = new();
    private ID3D11Device? _device;
    private ID3D11DeviceContext? _context;
    private IDirect3DDevice? _winrtDevice;
    private Direct3D11CaptureFramePool? _pool;
    private GraphicsCaptureSession? _session;
    private ID3D11Texture2D? _latest;
    private ID3D11Texture2D? _staging;
    private bool _hasNew;
    private bool _copyPending = true;

    private int _cropX, _cropY, _cropW, _cropH; // 相对采集项左上角的物理像素
    public int OutputWidth => _cropW;
    public int OutputHeight => _cropH;
    public int SourceWidth { get; private set; }
    public int SourceHeight { get; private set; }
    public bool IsRunning { get; private set; }

    /// <summary>创建 D3D11 设备（采集与编码共用）。</summary>
    public static (ID3D11Device device, ID3D11DeviceContext context, IDirect3DDevice winrtDevice) CreateDevice()
    {
        var flags = DeviceCreationFlags.BgraSupport;
        Result result = D3D11.D3D11CreateDevice(null, DriverType.Hardware, flags, new[]
        {
            FeatureLevel.Level_11_1, FeatureLevel.Level_11_0
        }, out ID3D11Device device, out var featureLevel, out ID3D11DeviceContext context);
        if (result.Failure)
        {
            // 某些虚拟机 / 远程桌面没有硬件 D3D，退回 WARP
            result = D3D11.D3D11CreateDevice(null, DriverType.Warp, flags, new[]
            {
                FeatureLevel.Level_11_1, FeatureLevel.Level_11_0
            }, out device, out featureLevel, out context);
            if (result.Failure) throw new COMException("D3D11CreateDevice failed: " + result, result.Code);
        }
        using var dxgiDevice = device.QueryInterface<IDXGIDevice>();
        int hr = CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice.NativePointer, out var inspectable);
        if (hr != 0) throw new COMException("CreateDirect3D11DeviceFromDXGIDevice failed", hr);
        try
        {
            var winrtDevice = WinRT.MarshalInterface<IDirect3DDevice>.FromAbi(inspectable);
            return (device, context, winrtDevice);
        }
        finally
        {
            Marshal.Release(inspectable);
        }
    }

    /// <summary>
    /// 启动采集。
    /// 整屏 / 区域：传入 monitor；区域用 crop（虚拟屏幕物理坐标），内部会换算为相对该显示器的坐标。
    /// 窗口：传入 windowHwnd（monitor 忽略）。
    /// </summary>
    public void Start(MonitorInfo? monitor, IntPtr windowHwnd, IntRect? crop, bool captureCursor)
    {
        GraphicsCaptureItem item;
        if (windowHwnd != IntPtr.Zero)
        {
            item = CreateItemForWindow(windowHwnd);
        }
        else
        {
            if (monitor == null) throw new ArgumentNullException(nameof(monitor));
            item = CreateItemForMonitor(monitor.HMonitor);
        }

        var size = item.Size;
        SourceWidth = size.Width;
        SourceHeight = size.Height;
        if (SourceWidth <= 0 || SourceHeight <= 0) throw new InvalidOperationException("采集目标尺寸为 0，无法录制。");

        if (crop is { IsValid: true } r && windowHwnd == IntPtr.Zero)
        {
            int rx = r.X - monitor!.Bounds.X;
            int ry = r.Y - monitor.Bounds.Y;
            rx = Math.Clamp(rx, 0, SourceWidth - 2);
            ry = Math.Clamp(ry, 0, SourceHeight - 2);
            _cropX = rx & ~1;
            _cropY = ry & ~1;
            _cropW = Math.Clamp(r.W, 2, SourceWidth - _cropX) & ~1;
            _cropH = Math.Clamp(r.H, 2, SourceHeight - _cropY) & ~1;
        }
        else
        {
            _cropX = 0; _cropY = 0; _cropW = SourceWidth & ~1; _cropH = SourceHeight & ~1;
        }

        (_device, _context, _winrtDevice) = CreateDevice();

        _pool = Direct3D11CaptureFramePool.CreateFreeThreaded(
            _winrtDevice,
            DirectXPixelFormat.B8G8R8A8UIntNormalized,
            3,
            size);
        _session = _pool.CreateCaptureSession(item);
        try { _session.IsCursorCaptureEnabled = captureCursor; } catch { }
        try
        {
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
                _session.IsBorderRequired = false;
        }
        catch { }
        try { _session.IsBorderRequired = false; } catch { }

        _pool.FrameArrived += OnFrameArrived;
        _session.StartCapture();
        IsRunning = true;
    }

    private void OnFrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        try
        {
            using var frame = sender.TryGetNextFrame();
            if (frame == null) return;

            var surface = frame.Surface;
            var access = WinRT.CastExtensions.As<IDirect3DDxgiInterfaceAccess>(surface);
            var iid = typeof(ID3D11Texture2D).GUID;
            int hr = access.GetInterface(ref iid, out var texPtr);
            if (hr != 0 || texPtr == IntPtr.Zero) return;
            {
                using var tex = new ID3D11Texture2D(texPtr);
                lock (_lock)
                {
                    if (_device == null || _context == null) return;
                    if (_latest == null)
                    {
                        var d = tex.Description;
                        var desc = new Texture2DDescription
                        {
                            Width = d.Width,
                            Height = d.Height,
                            MipLevels = 1,
                            ArraySize = 1,
                            Format = d.Format,
                            SampleDescription = new SampleDescription(1, 0),
                            Usage = ResourceUsage.Default,
                            BindFlags = BindFlags.None,
                            CPUAccessFlags = CpuAccessFlags.None,
                            MiscFlags = ResourceOptionFlags.None,
                        };
                        _latest = _device.CreateTexture2D(desc);
                        desc.Usage = ResourceUsage.Staging;
                        desc.CPUAccessFlags = CpuAccessFlags.Read;
                        _staging = _device.CreateTexture2D(desc);
                    }
                    _context.CopyResource(_latest, tex);
                    _hasNew = true;
                    _copyPending = true;
                }
            }
        }
        catch
        {
            // 单帧失败不影响后续
        }
    }

    private const int StillDrawingHr = unchecked((int)0x887A000A); // DXGI_ERROR_WAS_STILL_DRAWING

    /// <summary>写出线程调用：把最新一帧裁剪后拷贝到 dest（BGRA，行宽 = OutputWidth*4）。有新帧返回 true。</summary>
    public bool TryGrabFrame(ref byte[] dest)
    {
        var dstBuf = dest;
        // 不能用无超时 lock/Map：帧回调若卡在 GPU 拷贝或驱动上，会连带卡死写出线程甚至结束录制。
        // 短暂拿不到锁/帧没拷完就返回 false，写出循环按“重复上一帧”继续推进时间轴。
        if (!Monitor.TryEnter(_lock, 6)) return false;
        try
        {
            if (_latest == null || _staging == null || _context == null || !_hasNew) return false;
            try
            {
                if (_copyPending)
                {
                    _context.CopyResource(_staging, _latest);
                    _copyPending = false;
                }
                MappedSubresource mapped;
                try
                {
                    mapped = _context.Map(_staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
                }
                catch (SharpGen.Runtime.SharpGenException ex) when (ex.HResult == StillDrawingHr)
                {
                    return false; // 保留 _hasNew，下一个节拍再试
                }
                try
                {
                    int rowBytes = _cropW * 4;
                    unsafe
                    {
                        byte* srcBase = (byte*)mapped.DataPointer;
                        fixed (byte* dstBase = dstBuf)
                        {
                            for (int row = 0; row < _cropH; row++)
                            {
                                byte* src = srcBase + (long)(_cropY + row) * mapped.RowPitch + (long)_cropX * 4;
                                byte* dst = dstBase + (long)row * rowBytes;
                                Buffer.MemoryCopy(src, dst, rowBytes, rowBytes);
                            }
                        }
                    }
                }
                finally
                {
                    try { _context.Unmap(_staging, 0); } catch { }
                }
                _hasNew = false;
                _copyPending = true;
                return true;
            }
            catch
            {
                _hasNew = false;
                _copyPending = true;
                return false;
            }
        }
        finally
        {
            Monitor.Exit(_lock);
        }
    }

    public void Dispose()
    {
        if (!Monitor.TryEnter(_lock, 800)) return; // 回调/取帧正卡住时不再阻塞调用方（结束录制/UI）
        try
        {
            if (!IsRunning) return;
            IsRunning = false;
            try { _pool!.FrameArrived -= OnFrameArrived; } catch { }
            try { _session?.Dispose(); } catch { }
            try { _pool?.Dispose(); } catch { }
            try { _latest?.Dispose(); } catch { }
            try { _staging?.Dispose(); } catch { }
            try { _context?.Dispose(); } catch { }
            try { _device?.Dispose(); } catch { }
            try { _winrtDevice?.Dispose(); } catch { }
            _latest = null; _staging = null; _pool = null; _session = null; _context = null; _device = null; _winrtDevice = null;
        }
        finally
        {
            Monitor.Exit(_lock);
        }
    }
}

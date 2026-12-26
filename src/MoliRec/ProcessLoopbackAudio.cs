using System.Diagnostics;
using System.Runtime.InteropServices;

namespace MoliRec;

/// <summary>
/// WASAPI 进程环回采集（Windows 10 2004+ 的 Application Loopback）：
/// 通过 ActivateAudioInterfaceAsync + VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK，
/// 按 PID 采集指定进程（含子进程）正在播放的声音，不依赖默认输出设备，
/// 用于独占全屏游戏时常规设备环回拿不到系统声的兜底。
/// 注意：进程环回虚拟设备只支持固定 44.1kHz/16bit/双声道 PCM + LOOPBACK|EVENTCALLBACK，
/// 因此启动时会把共享 PcmTrack 的输入格式临时切到该格式（由引擎在停止兜底时还原）。
/// 所有 COM 对象都在专用采集线程上创建和使用，避免跨线程 apartment 封送问题。
/// </summary>
public sealed class ProcessLoopbackAudio : IDisposable
{
    // ---------------- COM 互操作 ----------------
    [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig] int Initialize(int shareMode, uint streamFlags, long hnsBufferDuration, long hnsPeriodicity, IntPtr pFormat, IntPtr audioSessionGuid);
        [PreserveSig] int GetBufferSize(out uint frames);
        [PreserveSig] int GetStreamLatency(out long latency);
        [PreserveSig] int GetCurrentPadding(out uint padding);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr pFormat, out IntPtr closest);
        [PreserveSig] int GetMixFormat(out IntPtr deviceFormat);
        [PreserveSig] int GetDevicePeriod(out long defaultPeriod, out long minPeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr h);
        [PreserveSig] int GetService(ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out object service);
    }

    [ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClient
    {
        [PreserveSig] int GetBuffer(out IntPtr data, out uint frames, out uint flags, out ulong devPos, out ulong qpcPos);
        [PreserveSig] int ReleaseBuffer(uint frames);
        [PreserveSig] int GetNextPacketSize(out uint frames);
    }

    [ComImport, Guid("41D949AB-9862-444A-80F6-C261334DA5EB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateAudioInterfaceCompletionHandler
    {
        void ActivateCompleted(IActivateAudioInterfaceAsyncOperation op);
    }

    [ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateAudioInterfaceAsyncOperation
    {
        [PreserveSig] int GetActivateResult(out int activateResult, out IntPtr activatedInterface);
    }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    private sealed class ActivationHandler : IActivateAudioInterfaceCompletionHandler
    {
        public readonly ManualResetEventSlim Done = new(false);
        public int Hr = -1;
        public IntPtr ClientPtr;
        public void ActivateCompleted(IActivateAudioInterfaceAsyncOperation op)
        {
            try
            {
                int hr = op.GetActivateResult(out int ar, out IntPtr iface);
                Hr = hr != 0 ? hr : ar;
                ClientPtr = iface;
            }
            catch (Exception ex) { Hr = ex.HResult; }
            finally { Done.Set(); }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPVARIANT
    {
        public ushort vt;
        public ushort r1, r2, r3;
        public ulong p1;
        public ulong p2;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WAVEFORMATEX
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateEventW(IntPtr attrs, bool manualReset, bool initialState, string? name);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);

    [DllImport("mmdevapi.dll", CharSet = CharSet.Unicode)]
    private static extern int ActivateAudioInterfaceAsync(
        string deviceInterfacePath, ref Guid riid, IntPtr activationParams,
        [MarshalAs(UnmanagedType.Interface)] IActivateAudioInterfaceCompletionHandler completionHandler,
        out IActivateAudioInterfaceAsyncOperation activationOperation);

    private static readonly Guid IID_IAudioClient = new("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
    private const string VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK = "VAD\\Process_Loopback";
    private const uint AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000;
    private const uint AUDCLNT_STREAMFLAGS_EVENTCALLBACK = 0x00040000;
    private const uint AUDCLNT_BUFFERFLAGS_SILENT = 0x00000002;
    private const int OutRate = 44100, OutCh = 2, OutBits = 16;
    private const int OutFrameBytes = OutCh * OutBits / 8;

    // ---------------- 实例（COM 对象只在采集线程创建/使用/释放） ----------------
    private IAudioClient? _client;
    private IAudioCaptureClient? _capture;
    private IntPtr _hEvent;
    private Thread? _thread;
    private volatile bool _running;
    private volatile bool _startedOk;
    private readonly PcmTrack _track;
    private readonly Func<bool>? _skipIf;
    private readonly ManualResetEventSlim? _ready;

    public int TargetPid { get; }
    public bool IsRunning => _running;
    public long LastPacketTick { get; private set; }
    public bool HasDeliveredAny { get; private set; }
    public string? Error { get; private set; }

    private ProcessLoopbackAudio(int pid, PcmTrack track, Func<bool>? skipIf, ManualResetEventSlim ready)
    {
        TargetPid = pid;
        _track = track;
        _skipIf = skipIf;
        _ready = ready;
    }

    /// <summary>启动对 <paramref name="pid"/> 进程树的环回采集；失败返回 null 并给出原因。</summary>
    public static ProcessLoopbackAudio? TryStart(int pid, PcmTrack track, Func<bool>? skipIf, out string error)
    {
        error = "";
        if (pid <= 0) { error = "invalid pid"; return null; }
        if (Environment.OSVersion.Version.Build < 19041) { error = "requires Windows 10 2004+"; return null; }

        var ready = new ManualResetEventSlim(false);
        var inst = new ProcessLoopbackAudio(pid, track, skipIf, ready);
        var th = new Thread(inst.ThreadMain) { IsBackground = true, Name = "MoliRec-ProcLoopback" };
        try { th.SetApartmentState(ApartmentState.MTA); } catch { }
        inst._thread = th;
        th.Start();
        if (!ready.Wait(6000)) { error = "process loopback start timeout"; return null; }
        if (!inst._startedOk)
        {
            error = inst.Error ?? "process loopback start failed";
            try { th.Join(500); } catch { }
            return null;
        }
        return inst;
    }

    private void ThreadMain()
    {
        try
        {
            _running = true;
            if (!ActivateAndStart(out string err))
            {
                Error = err;
                _running = false;
                _startedOk = false;
                _ready?.Set();
                return;
            }
            _startedOk = true;
            _ready?.Set();
            SampleLoop();
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            _startedOk = false;
            _ready?.Set();
        }
        finally
        {
            _running = false;
            CleanupCom();
        }
    }

    private bool ActivateAndStart(out string error)
    {
        error = "";
        IntPtr pParams = IntPtr.Zero, pProp = IntPtr.Zero;
        IActivateAudioInterfaceAsyncOperation? op = null;
        var handler = new ActivationHandler();
        try
        {
            // 激活参数：AUDIOCLIENT_ACTIVATION_PARAMS { ActivationType=PROCESS_LOOPBACK(1), { TargetProcessId=pid, mode=INCLUDE_TREE(0) } }
            pParams = Marshal.AllocHGlobal(12);
            Marshal.WriteInt32(pParams, 0, 1);
            Marshal.WriteInt32(pParams, 4, TargetPid);
            Marshal.WriteInt32(pParams, 8, 0);
            var pv = new PROPVARIANT { vt = 65 /*VT_BLOB*/, p1 = 12, p2 = (ulong)pParams.ToInt64() };
            pProp = Marshal.AllocHGlobal(Marshal.SizeOf<PROPVARIANT>());
            Marshal.StructureToPtr(pv, pProp, false);

            var iid = IID_IAudioClient;
            int hr = ActivateAudioInterfaceAsync(VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK, ref iid, pProp, handler, out op);
            if (hr != 0) { error = $"ActivateAudioInterfaceAsync 0x{hr:X8}"; return false; }
            if (!handler.Done.Wait(5000)) { error = "activation timeout"; return false; }
            if (handler.Hr != 0 || handler.ClientPtr == IntPtr.Zero) { error = $"activation failed 0x{handler.Hr:X8}"; return false; }

            var clientIid = IID_IAudioClient;
            int qhr = Marshal.QueryInterface(handler.ClientPtr, ref clientIid, out IntPtr pClient);
            if (qhr != 0 || pClient == IntPtr.Zero) { error = $"QI IAudioClient 0x{qhr:X8}"; return false; }
            try
            {
                _client = (IAudioClient)Marshal.GetObjectForIUnknown(pClient);
            }
            finally { Marshal.Release(pClient); }
            if (_client == null) { error = "no IAudioClient"; return false; }

            // 虚拟环回设备只接受固定 44.1kHz/16bit/双声道 PCM + LOOPBACK|EVENTCALLBACK
            const ushort block = (ushort)(OutCh * OutBits / 8);
            var fmt = new WAVEFORMATEX
            {
                wFormatTag = 1,
                nChannels = (ushort)OutCh,
                nSamplesPerSec = OutRate,
                nAvgBytesPerSec = (uint)(OutRate * block),
                nBlockAlign = block,
                wBitsPerSample = (ushort)OutBits,
                cbSize = 0,
            };
            IntPtr pFmt = Marshal.AllocHGlobal(Marshal.SizeOf<WAVEFORMATEX>());
            try
            {
                Marshal.StructureToPtr(fmt, pFmt, false);
                int ih = _client.Initialize(0, AUDCLNT_STREAMFLAGS_LOOPBACK | AUDCLNT_STREAMFLAGS_EVENTCALLBACK, 2_000_000, 0, pFmt, IntPtr.Zero);
                if (ih != 0) { error = $"IAudioClient.Initialize 0x{ih:X8}"; return false; }
            }
            finally { Marshal.FreeHGlobal(pFmt); }

            _hEvent = CreateEventW(IntPtr.Zero, false, false, null);
            if (_hEvent == IntPtr.Zero) { error = "CreateEvent failed"; return false; }
            hr = _client.SetEventHandle(_hEvent);
            if (hr != 0) { error = $"SetEventHandle 0x{hr:X8}"; return false; }

            Guid capIid = typeof(IAudioCaptureClient).GUID;
            hr = _client.GetService(ref capIid, out object capObj);
            if (hr != 0 || capObj is not IAudioCaptureClient capture) { error = $"GetService 0x{hr:X8}"; return false; }
            _capture = capture;

            hr = _client.Start();
            if (hr != 0) { error = $"Start 0x{hr:X8}"; return false; }

            // 共享 WAV 的输入格式临时切到 44.1k/16bit/2ch（引擎在关闭兜底时还原）
            _track.ResetInputFormat(new NAudio.Wave.WaveFormat(OutRate, OutBits, OutCh));
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
        finally
        {
            if (pParams != IntPtr.Zero) Marshal.FreeHGlobal(pParams);
            if (pProp != IntPtr.Zero) Marshal.FreeHGlobal(pProp);
            try { if (op != null) Marshal.ReleaseComObject(op); } catch { }
        }
    }

    private void SampleLoop()
    {
        var buf = new byte[1 << 16];
        var cap = _capture!;
        while (_running)
        {
            try
            {
                Thread.Sleep(8);
                int hr = cap.GetNextPacketSize(out uint next);
                if (hr != 0) { Error = $"GetNextPacketSize 0x{hr:X8}"; break; }
                while (_running && next > 0)
                {
                    hr = cap.GetBuffer(out IntPtr data, out uint frames, out uint flags, out _, out _);
                    if (hr != 0) { Error = $"GetBuffer 0x{hr:X8}"; break; }
                    try
                    {
                        if (frames > 0 && data != IntPtr.Zero)
                        {
                            long total = (long)frames * OutFrameBytes;
                            bool silent = (flags & AUDCLNT_BUFFERFLAGS_SILENT) != 0;
                            bool skip = _skipIf?.Invoke() == true;
                            long off = 0;
                            while (off < total)
                            {
                                int n = (int)Math.Min(buf.Length, total - off);
                                if (!skip)
                                {
                                    Marshal.Copy(IntPtr.Add(data, (int)off), buf, 0, n);
                                    if (silent) Array.Clear(buf, 0, n);
                                    _track.WriteInput(buf, n);
                                }
                                off += n;
                            }
                        }
                        if (frames > 0)
                        {
                            LastPacketTick = Stopwatch.GetTimestamp();
                            HasDeliveredAny = true;
                        }
                    }
                    finally
                    {
                        cap.ReleaseBuffer(frames);
                    }
                    hr = cap.GetNextPacketSize(out next);
                    if (hr != 0) break;
                }
            }
            catch (Exception ex) { Error = ex.Message; break; }
        }
        _running = false;
    }

    private void CleanupCom()
    {
        try { _client?.Stop(); } catch { }
        try { if (_capture != null) Marshal.FinalReleaseComObject(_capture); } catch { }
        try { if (_client != null) Marshal.FinalReleaseComObject(_client); } catch { }
        _capture = null; _client = null;
        try { if (_hEvent != IntPtr.Zero) CloseHandle(_hEvent); } catch { }
        _hEvent = IntPtr.Zero;
    }

    public void Dispose()
    {
        _running = false;
        try { _thread?.Join(1200); } catch { }
    }
}

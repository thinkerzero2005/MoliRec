using System.Diagnostics;
using System.IO;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace MoliRec;

public static class AudioDevices
{
    public static List<string> GetInputDeviceNames()
    {
        var list = new List<string>();
        try
        {
            using var en = new MMDeviceEnumerator();
            foreach (var d in en.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
            {
                try { list.Add(d.FriendlyName); } finally { d.Dispose(); }
            }
        }
        catch { }
        return list;
    }

    public static MMDevice? FindInputDevice(string name)
    {
        try
        {
            using var en = new MMDeviceEnumerator();
            if (!string.IsNullOrWhiteSpace(name))
            {
                foreach (var d in en.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
                {
                    if (string.Equals(d.FriendlyName, name, StringComparison.OrdinalIgnoreCase)) return d;
                    d.Dispose();
                }
            }
            return en.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia);
        }
        catch { return null; }
    }

    public static string GetDefaultInputName()
    {
        try
        {
            using var en = new MMDeviceEnumerator();
            using var d = en.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia);
            return d.FriendlyName;
        }
        catch { return ""; }
    }
}

/// <summary>
/// 把任意采样率 / 声道 / 位深的 PCM 实时转换为 48kHz、16bit、双声道立体声，写入 WAV 文件。
/// 同时计算电平（0..1）。
/// </summary>
public sealed class PcmTrack : IDisposable
{
    public const int OutRate = 48000;
    private readonly FileStream _fs;
    private readonly object _sync = new();
    private WaveFormat _inFormat;
    private bool _isFloat;
    private int _bytesPerSample;
    private int _channels;
    private int _inRate;
    private double _step; // 每个输入帧对应的输出帧数（inRate / 48000）

    private double _pos;          // 0..1 区间内的插值位置
    private bool _hasPrev;
    private float _prevL, _prevR;

    private readonly byte[] _outBuf = new byte[8192];
    private int _outLen;
    private long _frames;         // 已写出的输出帧（48k 立体声帧）
    private double _sumSq;        // 能量累计（用于录完后判断这一路是否几乎没声）
    private long _sqCount;
    public long Frames { get { lock (_sync) return _frames; } }
    public double DurationSeconds => Frames / (double)OutRate;
    /// <summary>整条（含补静音）输出轨的 RMS 电平 0..1。</summary>
    public double Rms { get { lock (_sync) return _sqCount > 0 ? Math.Sqrt(_sumSq / _sqCount) : 0; } }
    public float Level { get; private set; }
    public double Volume { get; set; } = 1.0;
    public volatile bool Muted;
    public volatile bool Paused;
    public string FilePath { get; }
    private bool _closed;

    private double _rmsAccum;
    private int _rmsFrames;
    public long LastDataTick { get; private set; } = global::System.Diagnostics.Stopwatch.GetTimestamp();
    // 诊断：音频包到达时刻与样本位置的时间差（wall - 已写音频时长），用于定位音画偏移
    public static Action<string>? Diag;
    public static long OriginTick;
    private long _diagPkts;
    private double _diagLagSum, _diagLagMax, _diagLagMin;
    // 起始对齐：WASAPI 环回/采集首包可能带着开始前已缓冲的数据，实测系统声会比真实时间超前 20~40ms、
    // 麦克风滞后约 20ms，导致成片“声音领先画面/两路声音互相错开”。首包到达时按墙钟对齐一次。
    private long _captureStartTick;
    private bool _alignDone;
    private int _skipOut;

    public PcmTrack(string path, WaveFormat inFormat)
    {
        FilePath = path;
        _inFormat = inFormat;
        ApplyFormat(inFormat);
        _fs = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.Read, 1 << 16);
        WriteHeader(0);
    }

    private void ApplyFormat(WaveFormat fmt)
    {
        _inRate = fmt.SampleRate;
        _channels = fmt.Channels;
        _isFloat = fmt.Encoding == WaveFormatEncoding.IeeeFloat ||
                   (fmt.Encoding == WaveFormatEncoding.Extensible && fmt.BitsPerSample == 32);
        _bytesPerSample = fmt.BitsPerSample / 8;
        if (_bytesPerSample <= 0) _bytesPerSample = 2;
        _step = _inRate / (double)OutRate;
    }

    /// <summary>采集源重建后输入格式可能改变（例如输出设备被切换），在继续写入同一 WAV 前调用。</summary>
    public void ResetInputFormat(WaveFormat fmt)
    {
        lock (_sync)
        {
            _inFormat = fmt;
            ApplyFormat(fmt);
            _hasPrev = false;
            _pos = 0;
        }
    }

    public NAudio.Wave.WaveFormat InputWaveFormat { get { lock (_sync) return _inFormat; } }

    // 当前输入格式快照（供进程环回兜底采集按同样格式送数据）
    public bool InputIsFloat { get { lock (_sync) return _isFloat; } }
    public int InputSampleRate { get { lock (_sync) return _inRate; } }
    public int InputChannels { get { lock (_sync) return _channels; } }
    public int InputBits { get { lock (_sync) return _bytesPerSample * 8; } }

    private void WriteHeader(long dataLen)
    {
        _fs.Position = 0;
        using var bw = new BinaryWriter(_fs, System.Text.Encoding.ASCII, leaveOpen: true);
        bw.Write(System.Text.Encoding.ASCII.GetBytes("RIFF"));
        bw.Write((uint)(36 + dataLen));
        bw.Write(System.Text.Encoding.ASCII.GetBytes("WAVE"));
        bw.Write(System.Text.Encoding.ASCII.GetBytes("fmt "));
        bw.Write((uint)16);
        bw.Write((ushort)1);
        bw.Write((ushort)2);
        bw.Write((uint)OutRate);
        bw.Write((uint)(OutRate * 4));
        bw.Write((ushort)4);
        bw.Write((ushort)16);
        bw.Write(System.Text.Encoding.ASCII.GetBytes("data"));
        bw.Write((uint)dataLen);
        _fs.Position = _fs.Length;
    }

    private float ReadSample(byte[] buf, int offset)
    {
        if (_isFloat)
        {
            return BitConverter.ToSingle(buf, offset);
        }
        switch (_bytesPerSample)
        {
            case 2:
                return BitConverter.ToInt16(buf, offset) / 32768f;
            case 3:
                {
                    int v = buf[offset] | (buf[offset + 1] << 8) | ((sbyte)buf[offset + 2] << 16);
                    return v / 8388608f;
                }
            case 4:
                return BitConverter.ToInt32(buf, offset) / 2147483648f;
            default:
                return 0;
        }
    }

    /// <summary>采集源真正开始录音的时刻（用于首包音画起始对齐）。</summary>
    public void MarkCaptureStart()
    {
        // 统一用会话的音视频时间轴原点（OriginTick），保证系统声/麦克风/视频三条轨对齐到同一墙钟起点
        _captureStartTick = OriginTick > 0 ? OriginTick : global::System.Diagnostics.Stopwatch.GetTimestamp();
        LastDataTick = _captureStartTick; // 避免首个音频包到达前的 200ms 内被补静音计时器抢先补零，干扰首包对齐
        _alignDone = false;
        _skipOut = 0;
    }

    public void WriteInput(byte[] buffer, int bytes)
    {
        lock (_sync)
        {
            if (_closed || Paused) return;
            long arrivalTick = global::System.Diagnostics.Stopwatch.GetTimestamp();
            LastDataTick = arrivalTick;
            int frameBytes = _channels * _bytesPerSample;
            if (frameBytes <= 0) return;
            int frames = bytes / frameBytes;
            if (!_alignDone)
            {
                _alignDone = true;
                if (_frames == 0 && _captureStartTick > 0)
                {
                    double relWallMs = (arrivalTick - _captureStartTick) * 1000.0 / global::System.Diagnostics.Stopwatch.Frequency;
                    double expectOutMs = frames / _step / OutRate * 1000.0;
                    double deltaMs = relWallMs - expectOutMs;
                    if (deltaMs > 4.0)
                    {
                        int pad = Math.Min((int)(deltaMs * OutRate / 1000.0), OutRate);
                        for (int k = 0; k < pad; k++) EmitFrame(0, 0);
                        try { Diag?.Invoke($"audio {Path.GetFileName(FilePath)} start-align pad={deltaMs:F0}ms (wall={relWallMs:F0} buf={expectOutMs:F0})"); } catch { }
                    }
                    else if (deltaMs < -4.0)
                    {
                        _skipOut = Math.Min((int)(-deltaMs * OutRate / 1000.0), OutRate);
                        try { Diag?.Invoke($"audio {Path.GetFileName(FilePath)} start-align trim={-deltaMs:F0}ms (wall={relWallMs:F0} buf={expectOutMs:F0})"); } catch { }
                    }
                }
            }
            int off = 0;
            for (int i = 0; i < frames; i++)
            {
                float l, r;
                if (_channels == 1)
                {
                    l = r = ReadSample(buffer, off);
                }
                else
                {
                    l = ReadSample(buffer, off);
                    r = ReadSample(buffer, off + _bytesPerSample);
                }
                off += frameBytes;

                if (!_hasPrev)
                {
                    _prevL = l; _prevR = r; _hasPrev = true; _pos = 0;
                    continue;
                }
                while (_pos < 1.0)
                {
                    float ol = (float)(_prevL + (l - _prevL) * _pos);
                    float or = (float)(_prevR + (r - _prevR) * _pos);
                    EmitFrame(ol, or);
                    _pos += _step;
                }
                _pos -= 1.0;
                _prevL = l; _prevR = r;
            }
            FlushOut();
            _diagPkts++;
            double freq = global::System.Diagnostics.Stopwatch.Frequency;
            double wall = (global::System.Diagnostics.Stopwatch.GetTimestamp() - OriginTick) / freq;
            double pos = _frames / (double)OutRate;
            double lagMs = (wall - pos) * 1000.0;
            if (_diagPkts == 1 || _diagPkts == 5 || _diagPkts % 100 == 0)
            {
                if (_diagPkts > 1) { _diagLagSum += lagMs; if (lagMs > _diagLagMax) _diagLagMax = lagMs; if (lagMs < _diagLagMin) _diagLagMin = lagMs; }
                else { _diagLagMin = _diagLagMax = lagMs; _diagLagSum = lagMs; }
                try { Diag?.Invoke($"audio {Path.GetFileName(FilePath)} pkt={_diagPkts} wall={wall:F3}s pos={pos:F3}s lag={lagMs:F0}ms (min={_diagLagMin:F0} max={_diagLagMax:F0})"); } catch { }
            }
            else { _diagLagSum += lagMs; if (lagMs > _diagLagMax) _diagLagMax = lagMs; if (lagMs < _diagLagMin) _diagLagMin = lagMs; }
        }
    }

    private void EmitFrame(float l, float r)
    {
        if (_skipOut > 0) { _skipOut--; return; }
        int frames = 1;
        if (Muted) { l = 0; r = 0; }
        float vol = (float)Volume;
        l *= vol; r *= vol;
        l = Math.Clamp(l, -1f, 1f); r = Math.Clamp(r, -1f, 1f);
        short sl = (short)(l * 32767f);
        short sr = (short)(r * 32767f);
        if (_outLen + 4 > _outBuf.Length) FlushOut();
        _outBuf[_outLen++] = (byte)(sl & 0xff);
        _outBuf[_outLen++] = (byte)((sl >> 8) & 0xff);
        _outBuf[_outLen++] = (byte)(sr & 0xff);
        _outBuf[_outLen++] = (byte)((sr >> 8) & 0xff);
        _frames++;
        double m = ((double)l * l + (double)r * r) * 0.5;
        _sumSq += m; _sqCount++;
        _rmsAccum += m; _rmsFrames++;
        if (_rmsFrames >= 1024)
        {
            double rms = Math.Sqrt(_rmsAccum / _rmsFrames);
            float lv = (float)Math.Min(1.0, rms * 3.2);
            Level = Math.Max(lv, Level * 0.80f);
            _rmsAccum = 0; _rmsFrames = 0;
        }
        _ = frames;
    }

    private void FlushOut()
    {
        if (_outLen > 0 && !_closed)
        {
            try { _fs.Write(_outBuf, 0, _outLen); } catch { }
            _outLen = 0;
        }
    }

    /// <summary>用静音补齐到指定帧数（保证系统声/麦克风两轨与视频等长）。</summary>
    public void PadTo(long targetFrames)
    {
        lock (_sync)
        {
            if (_closed) return;
            while (_frames < targetFrames)
            {
                long n = Math.Min(targetFrames - _frames, 2048);
                for (int i = 0; i < n; i++)
                {
                    EmitFrame(0, 0);
                }
            }
            FlushOut();
        }
    }

    public void Close()
    {
        lock (_sync)
        {
            if (_closed) return;
            FlushOut();
            _closed = true;
            try
            {
                long dataLen = _frames * 4;
                _fs.Flush();
                WriteHeader(dataLen);
                _fs.Flush();
                _fs.Dispose();
            }
            catch { }
        }
    }

    public void Dispose() => Close();
}

public sealed class AudioSource : IDisposable
{
    private IWaveIn? _capture;
    private readonly PcmTrack _track;
    private readonly bool _isSystem;
    private readonly string _micDeviceName;
    private readonly object _sync = new();
    private volatile bool _stopping;
    private volatile bool _disposed;
    public PcmTrack Track => _track;
    /// <summary>采集流异常停止（设备失效/被独占占用等），可调用 <see cref="TryRestart"/> 重建。</summary>
    public bool Failed { get; private set; }
    public string? Error { get; private set; }
    public long LastPacketTick { get; private set; } = global::System.Diagnostics.Stopwatch.GetTimestamp();

    public AudioSource(bool isSystem, string micDeviceName, string wavPath)
    {
        _isSystem = isSystem;
        _micDeviceName = micDeviceName;
        var cap = CreateCapture();
        _capture = cap;
        _track = new PcmTrack(wavPath, cap.WaveFormat);
    }

    private IWaveIn CreateCapture()
    {
        if (_isSystem)
            return new WasapiLoopbackCapture();
        var dev = AudioDevices.FindInputDevice(_micDeviceName);
        if (dev == null) throw new InvalidOperationException("No microphone device");
        return new WasapiCapture(dev, false, 30);
    }

    public void Start()
    {
        var cap = _capture!;
        cap.DataAvailable += OnData;
        cap.RecordingStopped += OnStopped;
        _track.MarkCaptureStart();
        cap.StartRecording();
        LastPacketTick = global::System.Diagnostics.Stopwatch.GetTimestamp();
    }

    private void OnData(object? sender, WaveInEventArgs e)
    {
        if (_stopping || _disposed) return;
        if (!ReferenceEquals(sender, _capture)) return;
        LastPacketTick = global::System.Diagnostics.Stopwatch.GetTimestamp();
        try { _track.WriteInput(e.Buffer, e.BytesRecorded); } catch { }
    }

    private void OnStopped(object? sender, StoppedEventArgs e)
    {
        if (_stopping || _disposed) return;
        if (!ReferenceEquals(sender, _capture)) return;
        // 非主动 Stop 的 RecordingStopped：音频设备被切换/失效、被独占占用等，标记为故障交给引擎自动重建
        Failed = true;
        Error = e.Exception?.Message ?? "capture stopped unexpectedly";
    }

    /// <summary>重建采集流（设备变更 / 失效后自恢复）。成功返回 true。</summary>
    public bool TryRestart()
    {
        lock (_sync)
        {
            if (_stopping || _disposed) return false;
            try
            {
                var old = _capture;
                if (old != null)
                {
                    try { old.DataAvailable -= OnData; } catch { }
                    try { old.RecordingStopped -= OnStopped; } catch { }
                    try { old.StopRecording(); } catch { }
                    try { old.Dispose(); } catch { }
                }
                _capture = null;
                var cap = CreateCapture();
                // 新设备格式可能变化（采样率/位深/声道），通知 PcmTrack 切换输入格式
                _track.ResetInputFormat(cap.WaveFormat);
                cap.DataAvailable += OnData;
                cap.RecordingStopped += OnStopped;
                _capture = cap;
                cap.StartRecording();
                LastPacketTick = global::System.Diagnostics.Stopwatch.GetTimestamp();
                Failed = false;
                Error = null;
                return true;
            }
            catch (Exception ex)
            {
                Failed = true;
                Error = ex.Message;
                return false;
            }
        }
    }

    public void Stop()
    {
        _stopping = true;
        lock (_sync)
        {
            try { _capture?.StopRecording(); } catch { }
        }
    }

    public void Dispose()
    {
        _stopping = true;
        _disposed = true;
        lock (_sync)
        {
            try
            {
                if (_capture != null)
                {
                    _capture.DataAvailable -= OnData;
                    _capture.RecordingStopped -= OnStopped;
                    _capture.Dispose();
                }
            }
            catch { }
            _capture = null;
        }
        _track.Close();
    }
}

/// <summary>录制时的音频引擎：管理系统声/麦克风两路采集、电平、暂停、静音与补静音。</summary>
public sealed class RecordingAudioEngine : IDisposable
{
    public AudioSource? System { get; private set; }
    public AudioSource? Mic { get; private set; }
    public bool HasSystem => System != null && !System.Failed;
    public bool HasMic => Mic != null;
    public bool SystemEnabled { get; }
    public bool MicEnabled { get; }
    public bool MicMuted => Mic?.Track.Muted ?? false;

    private readonly System.Threading.Timer _padTimer;
    private readonly Stopwatch _clock = new();
    private double _pausedAccumMs;
    private double _pauseStartMs;
    private volatile bool _paused;
    private volatile bool _closed;
    private volatile string? _notice;
    private long _sysNextTry, _micNextTry;
    private int _sysTries, _micTries;

    // 进程级系统声兜底（独占全屏游戏时常规设备环回可能收不到包）
    private ProcessLoopbackAudio? _procLoop;
    private long _procNextTry;
    private double _procLeaveSecs, _procPrimarySecs, _lastPadTicks;
    private int _forceProcPid;
    private NAudio.Wave.WaveFormat? _sysOrigFormat;
    private bool _sysFormatSwitched;

    public float SystemLevel { get; private set; }
    public float MicLevel { get; private set; }
    public string? ProcessLoopbackLastError { get; private set; }
    public bool ProcessLoopbackActive => _procLoop != null;

    /// <summary>取走并清空一条一次性提示（自动恢复/采集中断等）。</summary>
    public string? TakeNotice()
    {
        var n = _notice;
        _notice = null;
        return n;
    }

    public RecordingAudioEngine(string tempDir, AppSettings settings, string? micDeviceNameOverride = null)
    {
        SystemEnabled = settings.SystemAudioEnabled;
        MicEnabled = settings.MicrophoneEnabled;

        if (SystemEnabled)
        {
            try
            {
                System = new AudioSource(true, "", Path.Combine(tempDir, "sys.wav"));
                System.Track.Volume = settings.SystemVolume;
            }
            catch { System = null; }
        }
        if (MicEnabled)
        {
            try
            {
                var devName = micDeviceNameOverride ?? settings.MicDeviceName;
                Mic = new AudioSource(false, devName, Path.Combine(tempDir, "mic.wav"));
                Mic.Track.Volume = settings.MicVolume;
            }
            catch { Mic = null; }
        }
        _padTimer = new System.Threading.Timer(_ => PadTick(), null, 25, 25);
        int.TryParse(Environment.GetEnvironmentVariable("MOLIREC_FORCE_PROC_LOOPBACK_PID"), out _forceProcPid);
    }

    private double ActiveMs()
    {
        if (!_clock.IsRunning) return 0;
        double now = _clock.Elapsed.TotalMilliseconds;
        if (_paused) return _pauseStartMs - _pausedAccumMs;
        return now - _pausedAccumMs;
    }

    public void Start()
    {
        try { System?.Start(); } catch { }
        try { Mic?.Start(); } catch { }
        _clock.Start();
    }

    public void SetPaused(bool paused)
    {
        if (_paused == paused) return;
        if (paused)
        {
            _pauseStartMs = _clock.Elapsed.TotalMilliseconds;
            _paused = true;
        }
        else
        {
            _pausedAccumMs += _clock.Elapsed.TotalMilliseconds - _pauseStartMs;
            _paused = false;
        }
        if (System != null) { System.Track.Paused = paused; System.Track.Muted = paused; }
        if (Mic != null) { Mic.Track.Paused = paused; }
    }

    public void SetMicMuted(bool muted)
    {
        if (Mic != null) Mic.Track.Muted = muted;
    }

    private int _padBusy;

    private void PadTick()
    {
        if (_closed || _paused) return;
        if (Interlocked.Exchange(ref _padBusy, 1) == 1) return;
        try
        {
            double ms = ActiveMs();
            long target = (long)(ms * PcmTrack.OutRate / 1000.0);
            if (target <= 0) return;
            double nowTicks = global::System.Diagnostics.Stopwatch.GetTimestamp();
            double freq = global::System.Diagnostics.Stopwatch.Frequency;
            // 采集流出错（设备失效/被独占占用等）时自动重建，避免剩余时间一直补静音
            RecoverIfNeeded(System, true, nowTicks, freq);
            RecoverIfNeeded(Mic, false, nowTicks, freq);
            // 独占全屏游戏时常规环回收不到游戏声：尝试按前台游戏进程做进程级环回兜底
            UpdateProcessLoopback(nowTicks, freq);
            // 只有某一路超过 200ms 没有新数据（例如系统静音时回环采集不出包）才补静音，
            // 避免正常的分块到达被误判为“缺数据”而重复补零。
            if (System?.Track != null && (nowTicks - System.Track.LastDataTick) / freq > 0.2) System.Track.PadTo(target);
            if (Mic?.Track != null && (nowTicks - Mic.Track.LastDataTick) / freq > 0.2) Mic.Track.PadTo(target);
            SystemLevel = System?.Track.Level ?? 0;
            MicLevel = (Mic != null && !MicMuted) ? Mic.Track.Level : 0;
        }
        catch { }
        finally { Interlocked.Exchange(ref _padBusy, 0); }
    }

    private void RecoverIfNeeded(AudioSource? src, bool isSystem, double nowTicks, double freq)
    {
        if (src == null || !src.Failed) return;
        ref long nextTry = ref isSystem ? ref _sysNextTry : ref _micNextTry;
        ref int tries = ref isSystem ? ref _sysTries : ref _micTries;
        if (nowTicks < nextTry) return;
        nextTry = (long)(nowTicks + freq * (tries >= 3 ? 3.0 : 1.5));
        tries++;
        string name = isSystem ? Loc.S("系统声音", "System audio") : Loc.S("麦克风", "Microphone");
        if (src.TryRestart())
        {
            tries = 0;
            _notice = name + Loc.S("采集中断后已自动恢复。", " capture recovered automatically.");
        }
        else if (tries == 1 || tries == 4)
        {
            _notice = name + Loc.S("采集中断，正在尝试自动恢复…（若长时间未恢复，请检查默认音频设备是否被切换或被独占占用）",
                                  " capture stopped; trying to recover… (check the default audio device if this persists)");
        }
    }

    private void StopProcLoopback()
    {
        var pl = _procLoop;
        _procLoop = null;
        _procLeaveSecs = 0; _procPrimarySecs = 0;
        try { pl?.Dispose(); } catch { }
        // 进程环回要求固定 44.1k/16bit/2ch 输入格式；关闭兜底后把共享 WAV 的输入格式还原为设备环回的格式
        if (_sysFormatSwitched && System != null && _sysOrigFormat != null)
        {
            try { System.Track.ResetInputFormat(_sysOrigFormat); } catch { }
        }
        _sysFormatSwitched = false;
    }

    private bool ProcGatePrimaryRecent(double nowTicks, double freq)
    {
        // 标准设备环回最近 0.35s 内有新数据：说明它已能拿到声音，进程环回这一块跳过，避免同一路声音写两遍
        return System != null && (nowTicks - System.LastPacketTick) / freq < 0.35;
    }

    private static bool ProcAlive(int pid)
    {
        try { using var p = global::System.Diagnostics.Process.GetProcessById(pid); return !p.HasExited; }
        catch { return false; }
    }

    private void UpdateProcessLoopback(double nowTicks, double freq)
    {
        if (!SystemEnabled || System == null) return;
        double dt = _lastPadTicks > 0 ? (nowTicks - _lastPadTicks) / freq : 0.025;
        if (dt < 0 || dt > 1) dt = 0.025;
        _lastPadTicks = nowTicks;

        var cur = _procLoop;
        if (cur != null)
        {
            bool alive = cur.IsRunning && ProcAlive(cur.TargetPid);
            if (!alive) { StopProcLoopback(); return; }

            if (_forceProcPid > 0) return; // 测试强制模式：保持到停止

            double primarySilentSecs = (nowTicks - System.LastPacketTick) / freq;
            bool fgFull = Native.IsForegroundExclusiveLike(out int fgPid);
            if (!fgFull || fgPid != cur.TargetPid)
            {
                _procLeaveSecs += dt;
                if (_procLeaveSecs > 2.5) { StopProcLoopback(); return; }
            }
            else
            {
                _procLeaveSecs = 0;
            }
            // 标准环回持续有数据、且进程环回从未成功送出数据 → 说明标准环回本来就够用，关掉兜底
            if (primarySilentSecs < 0.35 && !cur.HasDeliveredAny)
            {
                _procPrimarySecs += dt;
                if (_procPrimarySecs > 1.5) { StopProcLoopback(); return; }
            }
            else
            {
                _procPrimarySecs = 0;
            }
            return;
        }

        int want;
        if (_forceProcPid > 0)
        {
            want = _forceProcPid;
        }
        else
        {
            if (!Native.IsForegroundExclusiveLike(out int fgPid)) return;
            double silentSecs = (nowTicks - System.LastPacketTick) / freq;
            if (silentSecs < 1.2) return; // 标准环回有数据，先不动
            want = fgPid;
        }
        if (want <= 0 || nowTicks < _procNextTry) return;
        _procNextTry = (long)(nowTicks + freq * 2.5);

        var origFmt = System.Track.InputWaveFormat;
        var pl = ProcessLoopbackAudio.TryStart(want, System.Track, () => ProcGatePrimaryRecent(Stopwatch.GetTimestamp(), Stopwatch.Frequency), out string err);
        if (pl != null)
        {
            _sysOrigFormat = origFmt;
            _sysFormatSwitched = true;
            _procLoop = pl;
            _procLeaveSecs = 0; _procPrimarySecs = 0;
            ProcessLoopbackLastError = null;
            _notice = Loc.S("已自动启用进程级系统声采集（兼容全屏游戏）。", "Process-level system audio capture started (for fullscreen games).");
        }
        else
        {
            ProcessLoopbackLastError = err;
        }
    }

    /// <summary>停止采集并补齐到当前活动时长，返回两路轨道是否存在。</summary>
    public void Stop(TimeSpan activeDuration)
    {
        if (_closed) return;
        _closed = true;
        try { _padTimer.Dispose(); } catch { }
        StopProcLoopback();
        try { System?.Stop(); } catch { }
        try { Mic?.Stop(); } catch { }
        // 给 WASAPI 一点时间把最后的数据吐出来
        Thread.Sleep(120);
        long target = (long)(activeDuration.TotalSeconds * PcmTrack.OutRate);
        try { if (System != null) System.Track.PadTo(Math.Max(target, System.Track.Frames)); } catch { }
        try { if (Mic != null) Mic.Track.PadTo(Math.Max(target, Mic.Track.Frames)); } catch { }
        SystemLevel = 0; MicLevel = 0;
    }

    public void Dispose()
    {
        _closed = true;
        try { _padTimer.Dispose(); } catch { }
        StopProcLoopback();
        try { System?.Dispose(); } catch { }
        try { Mic?.Dispose(); } catch { }
    }
}

/// <summary>设置页“试音检测”：同时显示系统声与麦克风的实时电平。</summary>
public sealed class AudioTester : IDisposable
{
    private WasapiLoopbackCapture? _sys;
    private WasapiCapture? _mic;
    private readonly object _lock = new();
    public float SystemLevel { get; private set; }
    public float MicLevel { get; private set; }
    public bool SystemRunning => _sys != null;
    public bool MicRunning => _mic != null;

    public void Start(string micDeviceName)
    {
        Stop();
        try
        {
            _sys = new WasapiLoopbackCapture();
            _sys.DataAvailable += OnSysData;
            _sys.StartRecording();
        }
        catch { _sys = null; }
        try
        {
            var dev = AudioDevices.FindInputDevice(micDeviceName);
            if (dev != null)
            {
                _mic = new WasapiCapture(dev, false, 30);
                _mic.DataAvailable += OnMicData;
                _mic.StartRecording();
            }
        }
        catch { _mic = null; }
    }

    private float Compute(byte[] buf, int bytes, WaveFormat fmt, ref float level)
    {
        float peak = 0;
        if (fmt.Encoding == WaveFormatEncoding.IeeeFloat || (fmt.Encoding == WaveFormatEncoding.Extensible && fmt.BitsPerSample == 32))
        {
            int n = bytes / 4;
            for (int i = 0; i < n; i++)
            {
                float v = Math.Abs(BitConverter.ToSingle(buf, i * 4));
                if (v > peak) peak = v;
            }
        }
        else
        {
            int n = bytes / 2;
            for (int i = 0; i < n; i++)
            {
                float v = Math.Abs(BitConverter.ToInt16(buf, i * 2) / 32768f);
                if (v > peak) peak = v;
            }
        }
        level = Math.Max(level * 0.80f, Math.Min(1f, peak * 1.6f));
        return level;
    }

    private void OnSysData(object? sender, WaveInEventArgs e)
    {
        lock (_lock)
        {
            if (_sys != null) SystemLevel = Compute(e.Buffer, e.BytesRecorded, _sys.WaveFormat, ref _sysLevel);
        }
    }
    private float _sysLevel, _micLevel;

    private void OnMicData(object? sender, WaveInEventArgs e)
    {
        lock (_lock)
        {
            if (_mic != null) MicLevel = Compute(e.Buffer, e.BytesRecorded, _mic.WaveFormat, ref _micLevel);
        }
    }

    public void Tick()
    {
        lock (_lock)
        {
            SystemLevel *= 0.92f;
            MicLevel *= 0.92f;
            if (SystemLevel < 0.004f) SystemLevel = 0;
            if (MicLevel < 0.004f) MicLevel = 0;
        }
    }

    public void Stop()
    {
        try { if (_sys != null) { _sys.DataAvailable -= OnSysData; _sys.StopRecording(); _sys.Dispose(); } } catch { }
        try { if (_mic != null) { _mic.DataAvailable -= OnMicData; _mic.StopRecording(); _mic.Dispose(); } } catch { }
        _sys = null; _mic = null; SystemLevel = 0; MicLevel = 0;
    }

    public void Dispose() => Stop();
}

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
    private readonly WaveFormat _inFormat;
    private readonly bool _isFloat;
    private readonly int _bytesPerSample;
    private readonly int _channels;
    private readonly int _inRate;
    private readonly double _step; // 每个输入帧对应的输出帧数（inRate / 48000）

    private double _pos;          // 0..1 区间内的插值位置
    private bool _hasPrev;
    private float _prevL, _prevR;

    private readonly byte[] _outBuf = new byte[8192];
    private int _outLen;
    private long _frames;         // 已写出的输出帧（48k 立体声帧）
    public long Frames => _frames;
    public double DurationSeconds => _frames / (double)OutRate;
    public float Level { get; private set; }
    public double Volume { get; set; } = 1.0;
    public volatile bool Muted;
    public volatile bool Paused;
    public string FilePath { get; }
    private bool _closed;

    private double _rmsAccum;
    private int _rmsFrames;
    public long LastDataTick { get; private set; } = global::System.Diagnostics.Stopwatch.GetTimestamp();

    public PcmTrack(string path, WaveFormat inFormat)
    {
        FilePath = path;
        _inFormat = inFormat;
        _inRate = inFormat.SampleRate;
        _channels = inFormat.Channels;
        _isFloat = inFormat.Encoding == WaveFormatEncoding.IeeeFloat ||
                   (inFormat.Encoding == WaveFormatEncoding.Extensible && inFormat.BitsPerSample == 32);
        _bytesPerSample = inFormat.BitsPerSample / 8;
        if (_bytesPerSample <= 0) _bytesPerSample = 2;
        _step = _inRate / (double)OutRate;
        _fs = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.Read, 1 << 16);
        WriteHeader(0);
    }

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

    public void WriteInput(byte[] buffer, int bytes)
    {
        if (_closed || Paused) return;
        LastDataTick = global::System.Diagnostics.Stopwatch.GetTimestamp();
        int frameBytes = _channels * _bytesPerSample;
        if (frameBytes <= 0) return;
        int frames = bytes / frameBytes;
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
    }

    private void EmitFrame(float l, float r)
    {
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

    public void Close()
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

    public void Dispose() => Close();
}

public sealed class AudioSource : IDisposable
{
    private IWaveIn? _capture;
    private readonly PcmTrack _track;
    private readonly bool _isSystem;
    private volatile bool _stopping;
    public PcmTrack Track => _track;
    public bool Failed { get; private set; }
    public string? Error { get; private set; }

    public AudioSource(bool isSystem, string micDeviceName, string wavPath)
    {
        _isSystem = isSystem;
        if (isSystem)
        {
            var cap = new WasapiLoopbackCapture();
            _capture = cap;
            _track = new PcmTrack(wavPath, cap.WaveFormat);
        }
        else
        {
            var dev = AudioDevices.FindInputDevice(micDeviceName);
            if (dev == null) throw new InvalidOperationException("No microphone device");
            var cap = new WasapiCapture(dev, false, 30);
            _capture = cap;
            _track = new PcmTrack(wavPath, cap.WaveFormat);
        }
    }

    public void Start()
    {
        var cap = _capture!;
        cap.DataAvailable += OnData;
        cap.RecordingStopped += OnStopped;
        cap.StartRecording();
    }

    private void OnData(object? sender, WaveInEventArgs e)
    {
        if (_stopping) return;
        try { _track.WriteInput(e.Buffer, e.BytesRecorded); } catch { }
    }

    private void OnStopped(object? sender, StoppedEventArgs e)
    {
        if (!_stopping && e.Exception != null)
        {
            Failed = true; Error = e.Exception.Message;
        }
    }

    public void Stop()
    {
        _stopping = true;
        try { _capture?.StopRecording(); } catch { }
    }

    public void Dispose()
    {
        _stopping = true;
        try { if (_capture != null) { _capture.DataAvailable -= OnData; _capture.RecordingStopped -= OnStopped; } } catch { }
        try { _capture?.Dispose(); } catch { }
        _capture = null;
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

    public float SystemLevel { get; private set; }
    public float MicLevel { get; private set; }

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

    private void PadTick()
    {
        if (_closed || _paused) return;
        try
        {
            double ms = ActiveMs();
            long target = (long)(ms * PcmTrack.OutRate / 1000.0);
            if (target <= 0) return;
            double nowTicks = global::System.Diagnostics.Stopwatch.GetTimestamp();
            double freq = global::System.Diagnostics.Stopwatch.Frequency;
            // 只有某一路超过 200ms 没有新数据（例如系统静音时回环采集不出包）才补静音，
            // 避免正常的分块到达被误判为“缺数据”而重复补零。
            if (System?.Track != null && (nowTicks - System.Track.LastDataTick) / freq > 0.2) System.Track.PadTo(target);
            if (Mic?.Track != null && (nowTicks - Mic.Track.LastDataTick) / freq > 0.2) Mic.Track.PadTo(target);
            SystemLevel = System?.Track.Level ?? 0;
            MicLevel = (Mic != null && !MicMuted) ? Mic.Track.Level : 0;
        }
        catch { }
    }

    /// <summary>停止采集并补齐到当前活动时长，返回两路轨道是否存在。</summary>
    public void Stop(TimeSpan activeDuration)
    {
        if (_closed) return;
        _closed = true;
        try { _padTimer.Dispose(); } catch { }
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

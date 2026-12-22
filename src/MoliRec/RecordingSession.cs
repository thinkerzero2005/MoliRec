using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;

namespace MoliRec;

public sealed class RecordingRequest
{
    public ScopeMode Mode { get; set; } = ScopeMode.Full;
    public MonitorInfo? Monitor { get; set; }
    public IntRect? Region { get; set; }
    public IntPtr WindowHwnd { get; set; }
    public string? FinalPath { get; set; }
}

public sealed class RecordingResult
{
    public bool Success { get; set; }
    public string? Error { get; set; }
    public string? FinalPath { get; set; }
    public string? MixedAudioPath { get; set; }
    public double DurationSeconds { get; set; }
    public long SizeBytes { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public int Fps { get; set; }
    public int Frames { get; set; }
    /// <summary>录制结束后给用户的非致命提醒（例如系统声轨几乎为空）。</summary>
    public string? Warning { get; set; }
}

public sealed class RecordingSession : IDisposable
{
    private readonly AppSettings _settings;
    private readonly RecordingRequest _req;
    private WgcCapturer? _capturer;
    private RecordingAudioEngine? _audio;
    private Process? _ffmpeg;
    private Stream? _stdin;
    private Thread? _writer;
    private volatile bool _running;
    private volatile bool _paused;
    private readonly StringBuilder _ffmpegLog = new();
    private string? _lastError;

    private readonly Stopwatch _clock = new();
    private double _pausedAccumMs;
    private double _pauseStartMs;
    private long _framesWritten;

    // 采集断流时的“自动暂停”：画面长时间没有新帧（典型：独占全屏游戏抓不到画面）时，
    // 不再把旧帧当新帧继续推进时间轴，而是把音画两条时间线的推进一起冻结，等新帧到来再继续，
    // 避免录出“画面冻结/落后、声音继续走”的声画错位文件。
    private const double StallPauseMs = 800;
    private volatile bool _autoPaused;
    private double _autoPauseAccumMs;
    private double _autoPauseStartMs;
    private volatile string? _notice;

    public bool IsCaptureStalled => _autoPaused;

    /// <summary>取走并清空一条一次性提示（采集断流自动暂停 / 系统声采集中断自动恢复等）。</summary>
    public string? TakeNotice()
    {
        var n = _notice;
        if (n != null) { _notice = null; return n; }
        return _audio?.TakeNotice();
    }

    public string TempDir { get; private set; } = "";
    public string FinalPath { get; private set; } = "";
    public string VideoTempPath { get; private set; } = "";
    public string? MixPath { get; set; }
    public int Width { get; private set; }
    public int Height { get; private set; }
    public int Fps { get; private set; }
    public bool IsRunning => _running;
    public bool IsPaused => _paused;
    public bool HasSystemAudio { get; private set; }
    public bool HasMicAudio { get; private set; }
    public bool MicMuted { get; private set; }
    public float SystemLevel => _audio?.SystemLevel ?? 0f;
    public float MicLevel => (_audio != null && !MicMuted) ? _audio.MicLevel : 0f;
    public string? ErrorMessage => _lastError;
    public long FramesWritten => Interlocked.Read(ref _framesWritten);

    public TimeSpan Elapsed
    {
        get
        {
            if (!_clock.IsRunning) return TimeSpan.Zero;
            double now = _clock.Elapsed.TotalMilliseconds;
            double active = _paused ? (_pauseStartMs - _pausedAccumMs) : (now - _pausedAccumMs);
            active -= _autoPauseAccumMs;
            if (_autoPaused) active -= (now - _autoPauseStartMs);
            return TimeSpan.FromMilliseconds(Math.Max(0, active));
        }
    }

    public RecordingSession(AppSettings settings, RecordingRequest req)
    {
        _settings = settings;
        _req = req;
        Fps = settings.Fps;
    }

    public static string BuildOutputPath(AppSettings s, string ext = ".mp4", string? dirOverride = null)
    {
        var dir = dirOverride ?? s.SaveDirectory;
        AppPaths.EnsureDir(dir);
        var prefix = string.IsNullOrWhiteSpace(s.FileNamePrefix) ? "茉莉录屏" : s.FileNamePrefix.Trim();
        var name = $"{prefix}_{DateTime.Now:yyyyMMdd_HHmmss}{ext}";
        var path = Path.Combine(dir, name);
        int n = 1;
        while (File.Exists(path))
        {
            path = Path.Combine(dir, $"{prefix}_{DateTime.Now:yyyyMMdd_HHmmss}_{n}{ext}");
            n++;
        }
        return path;
    }

    public void Start()
    {
        if (_running) return;
        AppPaths.EnsureDir(AppPaths.TempRoot);
        TempDir = Path.Combine(AppPaths.TempRoot, DateTime.Now.ToString("yyyyMMdd_HHmmss_fff") + "_" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(TempDir);
        VideoTempPath = Path.Combine(TempDir, "video.mp4");
        FinalPath = _req.FinalPath ?? BuildOutputPath(_settings);
        AppPaths.EnsureDir(Path.GetDirectoryName(FinalPath)!);

        try
        {
            _capturer = new WgcCapturer();
            _capturer.Start(_req.Monitor, _req.Mode == ScopeMode.Window ? _req.WindowHwnd : IntPtr.Zero,
                _req.Mode == ScopeMode.Region ? _req.Region : null, _settings.RecordCursor);
            Width = _capturer.OutputWidth;
            Height = _capturer.OutputHeight;

            _audio = new RecordingAudioEngine(TempDir, _settings);
            HasSystemAudio = _audio.System != null;
            HasMicAudio = _audio.Mic != null;
            MixPath = _settings.MixAudioFile ? BuildMixPath(FinalPath) : null;

            var (crf, preset) = _settings.VideoParams;
            var psi = MediaTools.CreateVideoEncoderArgs(VideoTempPath, Width, Height, Fps, crf, preset);
            _ffmpeg = new Process { StartInfo = psi };
            _ffmpeg.ErrorDataReceived += (_, e) =>
            {
                if (e.Data != null)
                {
                    lock (_ffmpegLog) { if (_ffmpegLog.Length < 4000) _ffmpegLog.AppendLine(e.Data); }
                }
            };
            _ffmpeg.Start();
            _ffmpeg.BeginErrorReadLine();
            _stdin = _ffmpeg.StandardInput.BaseStream;

            var meta = new SessionMeta
            {
                StartedAt = DateTime.Now,
                Width = Width,
                Height = Height,
                Fps = Fps,
                HasSystem = HasSystemAudio,
                HasMic = HasMicAudio,
                Mix = _settings.MixAudioFile,
                FinalPath = FinalPath,
            };
            File.WriteAllText(Path.Combine(TempDir, "session.json"), JsonSerializer.Serialize(meta, SettingsService.JsonOpts));

            _audio.Start();
            _clock.Start();
            _running = true;
            _writer = new Thread(WriterLoop) { IsBackground = true, Name = "MoliRec-Writer" };
            _writer.Start();
        }
        catch
        {
            try { _running = false; } catch { }
            try { _capturer?.Dispose(); } catch { }
            try { _audio?.Dispose(); } catch { }
            try { if (_ffmpeg is { HasExited: false }) _ffmpeg.Kill(true); } catch { }
            try { if (Directory.Exists(TempDir)) Directory.Delete(TempDir, true); } catch { }
            throw;
        }
    }

    private static string BuildMixPath(string finalPath)
    {
        var dir = Path.GetDirectoryName(finalPath)!;
        var name = Path.GetFileNameWithoutExtension(finalPath) + "_mixed.m4a";
        return Path.Combine(dir, name);
    }

    private void EnterAutoPause()
    {
        if (_autoPaused) return;
        _autoPauseStartMs = _clock.Elapsed.TotalMilliseconds;
        _autoPaused = true;
        _audio?.SetPaused(_paused || _autoPaused);
        _notice = Loc.S("画面超过 0.8 秒未更新，已自动暂停计时（若是全屏游戏，请改用「无边框窗口」）",
                        "Screen hasn't updated for 0.8s; timing paused (use Borderless Window for fullscreen games)");
    }

    private void ExitAutoPause()
    {
        if (!_autoPaused) return;
        _autoPauseAccumMs += _clock.Elapsed.TotalMilliseconds - _autoPauseStartMs;
        _autoPaused = false;
        _audio?.SetPaused(_paused || _autoPaused);
    }

    private void WriterLoop()
    {
        int frameBytes = Width * Height * 4;
        var frame = new byte[frameBytes];
        bool haveFrame = false;
        double intervalTicks = Stopwatch.Frequency / (double)Fps;
        long next = Stopwatch.GetTimestamp();
        long lastNewFrame = next;
        long lastStallCheck = 0;
        try
        {
            while (_running)
            {
                if (_paused)
                {
                    Thread.Sleep(4);
                    next = Stopwatch.GetTimestamp();
                    lastNewFrame = next;
                    continue;
                }
                if (_autoPaused)
                {
                    // 断流自动暂停中：只等新帧，不写帧、不推进时间轴
                    if (_capturer!.TryGrabFrame(frame))
                    {
                        haveFrame = true;
                        lastNewFrame = Stopwatch.GetTimestamp();
                        ExitAutoPause();
                        next = Stopwatch.GetTimestamp() - (long)intervalTicks;
                    }
                    else
                    {
                        Thread.Sleep(8);
                        continue;
                    }
                }
                long now = Stopwatch.GetTimestamp();
                double waitMs = (next - now) * 1000.0 / Stopwatch.Frequency;
                if (waitMs > 1.0)
                {
                    Thread.Sleep((int)Math.Min(waitMs, 8));
                    continue;
                }
                if (waitMs > 0) Thread.SpinWait(150);

                bool got = _capturer!.TryGrabFrame(frame);
                if (got)
                {
                    haveFrame = true;
                    lastNewFrame = Stopwatch.GetTimestamp();
                }
                else
                {
                    long t = Stopwatch.GetTimestamp();
                    if ((t - lastStallCheck) * 1000.0 / Stopwatch.Frequency >= 150)
                    {
                        lastStallCheck = t;
                        double silentMs = (t - lastNewFrame) * 1000.0 / Stopwatch.Frequency;
                        // 只有“前台是类似独占全屏的无标题栏全屏窗口”才判定为抓屏被阻断；
                        // 普通桌面/窗口画面静止时不暂停（继续重复上一帧是正确的，音频也继续）。
                        if (silentMs >= StallPauseMs && (!haveFrame || Native.IsForegroundExclusiveLike()))
                        {
                            EnterAutoPause();
                            next = Stopwatch.GetTimestamp();
                            continue;
                        }
                    }
                }
                if (haveFrame)
                {
                    _stdin!.Write(frame, 0, frameBytes);
                    Interlocked.Increment(ref _framesWritten);
                }
                next += (long)intervalTicks;
                long after = Stopwatch.GetTimestamp();
                if (after - next > (long)(intervalTicks * 3)) next = after;
            }
        }
        catch (Exception ex)
        {
            _lastError = "video pipe: " + ex.Message;
            _running = false;
        }
    }

    public void SetPaused(bool paused)
    {
        if (!_running || _paused == paused) return;
        if (paused)
        {
            if (_autoPaused) ExitAutoPause(); // 用户手动暂停接管自动暂停
            _pauseStartMs = _clock.Elapsed.TotalMilliseconds;
            _paused = true;
        }
        else
        {
            _pausedAccumMs += _clock.Elapsed.TotalMilliseconds - _pauseStartMs;
            _paused = false;
        }
        _audio?.SetPaused(_paused || _autoPaused);
    }

    public void SetMicMuted(bool muted)
    {
        MicMuted = muted;
        _audio?.SetMicMuted(muted);
    }

    public async Task<RecordingResult> StopAsync()
    {
        var result = new RecordingResult { Fps = Fps };
        _running = false;
        if (_autoPaused) ExitAutoPause();
        _paused = false;
        try { _writer?.Join(2500); } catch { }
        _clock.Stop();

        long frames = Interlocked.Read(ref _framesWritten);
        double activeSeconds = frames > 0 ? frames / (double)Fps : Elapsed.TotalSeconds;

        // 关闭 ffmpeg 输入，等它写完分片文件
        try { _stdin?.Flush(); } catch { }
        try { _stdin?.Close(); } catch { }
        try
        {
            if (_ffmpeg != null && !_ffmpeg.HasExited)
            {
                var done = await Task.Run(() => _ffmpeg.WaitForExit(12000));
                if (!done) { try { _ffmpeg.Kill(true); } catch { } _ffmpeg.WaitForExit(3000); }
            }
        }
        catch { }

        try { _audio?.Stop(TimeSpan.FromSeconds(activeSeconds)); } catch { }
        // 收尾前检查系统声轨是否几乎没采到数据（独占全屏/独占音频时 WASAPI 环回会拿不到游戏声音）
        try
        {
            if (_settings.SystemAudioEnabled && HasSystemAudio)
            {
                var sysTrack = _audio?.System?.Track;
                if (sysTrack != null && sysTrack.Rms < 0.0015)
                {
                    result.Warning = Loc.S(
                        "本次几乎没有录到系统声音：若游戏或播放器使用「独占全屏」或「独占音频」，系统声音不会被采集；建议改用「无边框窗口」并确认游戏输出到默认播放设备。",
                        "Almost no system audio was captured. If the game/player uses exclusive fullscreen or exclusive audio, switch to Borderless Window and keep audio on the default output device.");
                }
            }
        }
        catch { }
        // 必须在 mux 之前关闭 WAV（回写文件头中的真实长度），否则 ffmpeg 读到的头仍是 0
        try { _audio?.Dispose(); } catch { }
        try { _capturer?.Dispose(); } catch { }
        _capturer = null;

        bool hasSys = HasSystemAudio && File.Exists(Path.Combine(TempDir, "sys.wav"));
        bool hasMic = HasMicAudio && File.Exists(Path.Combine(TempDir, "mic.wav"));
        string? err = _lastError ?? VideoError();

        if (frames == 0 || err != null && !File.Exists(VideoTempPath))
        {
            result.Success = false;
            result.Error = err ?? Loc.S("没有采集到任何画面。", "No frames were captured.");
            CleanupTemp(keep: false);
            try { _audio?.Dispose(); } catch { }
            return result;
        }

        var (ok, muxErr) = await MediaTools.MuxAsync(
            VideoTempPath,
            hasSys ? Path.Combine(TempDir, "sys.wav") : null,
            hasMic ? Path.Combine(TempDir, "mic.wav") : null,
            _settings.MixAudioFile,
            FinalPath,
            MixPath);
        try { _audio?.Dispose(); } catch { }

        if (!ok)
        {
            result.Success = false;
            result.Error = Loc.S("合并音视频失败：", "Mux failed: ") + muxErr;
            result.FinalPath = FinalPath;
            // 保留临时目录，下次启动时自动尝试恢复
            return result;
        }

        string? mixOut = null;
        if (!string.IsNullOrEmpty(MixPath) && File.Exists(MixPath)) mixOut = MixPath;
        bool backupKept = !string.IsNullOrEmpty(mixOut);
        CleanupTemp(keep: backupKept);
        if (backupKept)
        {
            try { Directory.Delete(TempDir, true); } catch { }
        }

        result.Success = true;
        result.FinalPath = FinalPath;
        result.MixedAudioPath = mixOut;
        result.DurationSeconds = Math.Round(activeSeconds, 2);
        result.SizeBytes = new FileInfo(FinalPath).Length;
        result.Width = Width; result.Height = Height; result.Frames = (int)frames;
        return result;
    }

    private void CleanupTemp(bool keep)
    {
        if (keep) return;
        if (Environment.GetEnvironmentVariable("LITEREC_KEEP_TEMP") == "1") return;
        try { if (Directory.Exists(TempDir)) Directory.Delete(TempDir, true); } catch { }
    }

    private string? VideoError()
    {
        try
        {
            if (File.Exists(VideoTempPath) && new FileInfo(VideoTempPath).Length > 1024) return null;
        }
        catch { }
        lock (_ffmpegLog)
        {
            var t = _ffmpegLog.ToString().Trim();
            if (t.Length > 0) return t;
        }
        return _lastError;
    }

    public void Dispose()
    {
        _running = false;
        try { _writer?.Join(1000); } catch { }
        try { _stdin?.Dispose(); } catch { }
        try { if (_ffmpeg is { HasExited: false }) _ffmpeg.Kill(true); } catch { }
        try { _capturer?.Dispose(); } catch { }
        try { _audio?.Dispose(); } catch { }
    }
}

public static class RecoveryService
{
    /// <summary>启动时扫描未完成的录制并自动恢复；返回恢复出的文件列表。</summary>
    public static async Task<List<string>> RecoverPendingAsync(Action<string>? log = null)
    {
        var recovered = new List<string>();
        try
        {
            if (!Directory.Exists(AppPaths.TempRoot)) return recovered;
            foreach (var dir in Directory.GetDirectories(AppPaths.TempRoot))
            {
                var metaPath = Path.Combine(dir, "session.json");
                var video = Path.Combine(dir, "video.mp4");
                if (!File.Exists(metaPath) || !File.Exists(video)) { TryDeleteDir(dir); continue; }
                SessionMeta? meta = null;
                try { meta = JsonSerializer.Deserialize<SessionMeta>(File.ReadAllText(metaPath)); } catch { }
                if (meta == null || new FileInfo(video).Length < 2048) { TryDeleteDir(dir); continue; }

                var sys = Path.Combine(dir, "sys.wav");
                var mic = Path.Combine(dir, "mic.wav");
                bool hasSys = File.Exists(sys) && new FileInfo(sys).Length > 44;
                bool hasMic = File.Exists(mic) && new FileInfo(mic).Length > 44;
                try { if (hasSys) MediaTools.PatchWavHeader(sys); } catch { }
                try { if (hasMic) MediaTools.PatchWavHeader(mic); } catch { }

                var orig = string.IsNullOrWhiteSpace(meta.FinalPath)
                    ? RecordingSession.BuildOutputPath(SettingsService.Current)
                    : meta.FinalPath;
                var dirOut = Path.GetDirectoryName(orig)!;
                AppPaths.EnsureDir(dirOut);
                var baseName = Path.GetFileNameWithoutExtension(orig);
                var recoveredPath = Path.Combine(dirOut, baseName + "_已恢复.mp4");
                int n = 1;
                while (File.Exists(recoveredPath))
                {
                    recoveredPath = Path.Combine(dirOut, baseName + $"_已恢复_{n}.mp4");
                    n++;
                }

                var (ok, err) = await MediaTools.MuxAsync(video, hasSys ? sys : null, hasMic ? mic : null, false, recoveredPath, null);
                log?.Invoke($"recover {dir}: ok={ok} {err}");
                if (ok)
                {
                    TryDeleteDir(dir);
                    var fi = new FileInfo(recoveredPath);
                    HistoryService.Add(new HistoryEntry
                    {
                        Path = recoveredPath,
                        CreatedAt = meta.StartedAt,
                        DurationSeconds = 0,
                        SizeBytes = fi.Length,
                        Kind = "video",
                        Note = "recovered",
                    });
                    recovered.Add(recoveredPath);
                }
            }
        }
        catch (Exception ex) { log?.Invoke("recover error: " + ex.Message); }
        return recovered;
    }

    private static void TryDeleteDir(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
    }
}

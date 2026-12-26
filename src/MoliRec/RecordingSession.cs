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
    private IFrameCapturer? _capturer;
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
    private long _vDiagCount, _vAgeSumUs, _vAgeMaxUs, _vPtsLagMinUs = long.MaxValue, _vPtsLagMaxUs = long.MinValue;
    private long _vLoopOriginTick;
    private const double VDiagMin = 0.0;

    // 采集断流时的“自动暂停”：画面长时间没有新帧（典型：独占全屏游戏抓不到画面）时，
    // 不再把旧帧当新帧继续推进时间轴，而是把音画两条时间线的推进一起冻结，等新帧到来再继续，
    // 避免录出“画面冻结/落后、声音继续走”的声画错位文件。
    private const double StallPauseMs = 800;
    private volatile bool _autoPaused;
    private double _autoPauseAccumMs;
    private double _autoPauseStartMs;
    private volatile string? _notice;
    private readonly object _diagLock = new();

    /// <summary>把关键事件写入临时目录的 session.log，便于排查录制/结束阶段的异常（失败静默）。</summary>
    private void Diag(string msg)
    {
        try
        {
            if (string.IsNullOrEmpty(TempDir)) return;
            lock (_diagLock)
            {
                var path = Path.Combine(TempDir, "session.log");
                if (File.Exists(path) && new FileInfo(path).Length > 2 * 1024 * 1024) return;
                File.AppendAllText(path, $"{DateTime.Now:HH:mm:ss.fff} {msg}\r\n", Encoding.UTF8);
            }
        }
        catch { }
    }

    /// <summary>在限定时间内执行清理动作；超时仅记录，绝不无限阻塞停止流程。</summary>
    private void RunBounded(string name, Action action, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var t = Task.Run(action);
            if (!t.Wait(timeoutMs)) Diag($"{name} timeout after {timeoutMs}ms");
            else Diag($"{name} ok {sw.ElapsedMilliseconds}ms");
        }
        catch (Exception ex)
        {
            Diag($"{name} error: {ex.GetBaseException().Message}");
        }
    }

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
    public string CaptureBackendUsed { get; private set; } = "wgc";
    public string? CaptureFallbackNote { get; private set; }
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
            IFrameCapturer capturer;
            bool wantDxgi = string.Equals(_settings.CaptureBackend, "dxgi", StringComparison.OrdinalIgnoreCase) && _req.Mode != ScopeMode.Window;
            DxgiDupCapturer? dx = null;
            if (wantDxgi)
            {
                try
                {
                    DxgiDupCapturer.Diag = Diag;
                    dx = new DxgiDupCapturer();
                    dx.Start(_req.Monitor, IntPtr.Zero, _req.Mode == ScopeMode.Region ? _req.Region : null, _settings.RecordCursor);
                }
                catch (Exception dxEx)
                {
                    CaptureFallbackNote = dxEx.Message;
                    try { dx?.Dispose(); } catch { }
                    dx = null; // 兼容模式不可用（旋转屏/驱动/远程会话等）时自动回退到标准捕获
                }
            }
            if (dx != null)
            {
                capturer = dx;
                CaptureBackendUsed = "dxgi";
            }
            else
            {
                var wgc = new WgcCapturer();
                wgc.Start(_req.Monitor, _req.Mode == ScopeMode.Window ? _req.WindowHwnd : IntPtr.Zero,
                    _req.Mode == ScopeMode.Region ? _req.Region : null, _settings.RecordCursor);
                capturer = wgc;
                CaptureBackendUsed = "wgc";
            }
            _capturer = capturer;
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

            PcmTrack.OriginTick = Stopwatch.GetTimestamp();
            PcmTrack.Diag = Diag;
            _audio.Start();
            _clock.Start();
            _running = true;
            _writer = new Thread(WriterLoop) { IsBackground = true, Name = "MoliRec-Writer" };
            _writer.Start();
            Diag($"start backend={CaptureBackendUsed} {Width}x{Height}@{Fps} nvenc={MediaTools.NvencAvailable} sys={HasSystemAudio} mic={HasMicAudio}" +
                 (CaptureFallbackNote != null ? " dxgiFallback=" + CaptureFallbackNote : ""));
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
        Diag("auto-pause: no new frames for 0.8s while foreground looks exclusive-fullscreen");
    }

    private void ExitAutoPause()
    {
        if (!_autoPaused) return;
        _autoPauseAccumMs += _clock.Elapsed.TotalMilliseconds - _autoPauseStartMs;
        _autoPaused = false;
        _audio?.SetPaused(_paused || _autoPaused);
        Diag("auto-pause ended");
    }

    private void WriterLoop()
    {
        int frameBytes = Width * Height * 4;
        var frame = new byte[frameBytes];
        bool haveFrame = false;
        double intervalTicks = Stopwatch.Frequency / (double)Fps;
        // 视频时间轴(帧号/Fps)必须与音频 WAV 样本位置锚定在同一个原点 OriginTick，
        // 否则写出线程启动晚了几十毫秒会让整段视频比声音晚同样多。
        long next = PcmTrack.OriginTick > 0 ? PcmTrack.OriginTick : Stopwatch.GetTimestamp();
        _vLoopOriginTick = next;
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
                    if (_capturer!.TryGrabFrame(ref frame))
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

                bool got = _capturer!.TryGrabFrame(ref frame);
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
                // 诊断：所写帧的画面采集时刻距现在多久，以及视频时间轴(帧号/Fps)相对真实经过时间是否漂移
                try
                {
                    long nowT = Stopwatch.GetTimestamp();
                    double us = 1000000.0 / Stopwatch.Frequency;
                    long pub = DxgiDupCapturer.LastPublishTick;
                    if (got && pub > 0)
                    {
                        long ageUs = (long)((nowT - pub) * us);
                        if (ageUs < 0) ageUs = 0;
                        _vAgeSumUs += ageUs; if (ageUs > _vAgeMaxUs) _vAgeMaxUs = ageUs; _vDiagCount++;
                    }
                    double ptsMs = Interlocked.Read(ref _framesWritten) * 1000.0 / Fps;
                    double wallMs = (nowT - _vLoopOriginTick) / (double)Stopwatch.Frequency * 1000.0;
                    long lagUs = (long)((ptsMs - wallMs) * 1000.0);
                    if (lagUs < _vPtsLagMinUs) _vPtsLagMinUs = lagUs;
                    if (lagUs > _vPtsLagMaxUs) _vPtsLagMaxUs = lagUs;
                }
                catch { }
                next += (long)intervalTicks;
                long after = Stopwatch.GetTimestamp();
                // 写管道/编码偶发阻塞时，不能“跳过后面的时间槽”（那会让视频时长比真实时间短，声音正常 → 越录越不同步）。
                // 若已落后一个以上的节拍，用刚写出的这一帧补占缺失的时间槽（重复帧编码很便宜，画面短暂停顿但时间轴与音频一致）。
                if (haveFrame)
                {
                    // 只要落后（编码/磁盘偶发阻塞），就用重复帧补占错过的时间槽直到追平；
                    // 绝不把时间轴向前跳过，否则视频流时长会短于真实时间，和音频越来越不同步。
                    int guard = 0;
                    while (_running && !_paused && !_autoPaused && next <= after && guard < 600)
                    {
                        // 补占时间槽时也取一次最新画面，避免用同一张旧帧连续撑满多达 600 个槽位（10 秒@60fps），
                        // 否则一旦编码/管道出现短暂停顿，视频画面会被冻结很久而声音继续走 → 声音领先画面。
                        _capturer!.TryGrabFrame(ref frame);
                        _stdin!.Write(frame, 0, frameBytes);
                        Interlocked.Increment(ref _framesWritten);
                        next += (long)intervalTicks;
                        guard++;
                        after = Stopwatch.GetTimestamp();
                    }
                    if (next < after) next = after; // 极端情况（超过 600 帧积压）才放弃追赶
                }
                else
                {
                    if (after - next > (long)(intervalTicks * 20)) next = after;
                }
            }
        }
        catch (Exception ex)
        {
            _lastError = "video pipe: " + ex.Message;
            _running = false;
            Diag("writer error: " + ex.Message + $" frames={Interlocked.Read(ref _framesWritten)}");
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

    public Task<RecordingResult> StopAsync(Action<string>? onStage = null)
    {
        // 整个停止/收尾流程都放到后台线程执行：即使某个采集/音频组件在驱动里卡住，
        // 也只是后台等待超时，不会冻结 UI 线程（之前全屏游戏 + 兼容模式停止时界面变白卡死）。
        return Task.Run(() => StopCoreAsync(onStage));
    }

    private async Task<RecordingResult> StopCoreAsync(Action<string>? onStage = null)
    {
        var result = new RecordingResult { Fps = Fps };
        Diag("stop begin");
        try { onStage?.Invoke(Loc.S("正在结束录制并整理临时文件…", "Finishing capture and preparing files…")); } catch { }
        _running = false;
        if (_autoPaused) ExitAutoPause();
        _paused = false;

        var sw = Stopwatch.StartNew();
        try { _writer?.Join(2500); } catch { }
        bool writerAlive = false;
        try { writerAlive = _writer != null && _writer.IsAlive; } catch { }
        Diag($"writer join {sw.ElapsedMilliseconds}ms alive={writerAlive}");
        Diag($"dxgi frame age: presentAvg={DxgiDupCapturer.PresentAgeAvgMs:F1}ms presentMax={DxgiDupCapturer.PresentAgeMaxMs:F1}ms procAvg={DxgiDupCapturer.ProcAvgMs:F1}ms procMax={DxgiDupCapturer.ProcMaxMs:F1}ms");
        Diag($"video diag: written={Interlocked.Read(ref _framesWritten)} ageAvg={(_vDiagCount > 0 ? _vAgeSumUs / 1000.0 / _vDiagCount : -1):F1}ms ageMax={_vAgeMaxUs / 1000.0:F1}ms ptsLagMin={_vPtsLagMinUs / 1000.0:F1}ms ptsLagMax={_vPtsLagMaxUs / 1000.0:F1}ms");
        _clock.Stop();

        long frames = Interlocked.Read(ref _framesWritten);
        double activeSeconds = frames > 0 ? frames / (double)Fps : Elapsed.TotalSeconds;

        // 关闭 ffmpeg 输入，等它写完分片文件（关闭管道同时能让卡在 Write 的写出线程退出）
        // 关闭管道也可能在极端驱动/管道阻塞时卡住，因此同样限时，超时则直接结束 ffmpeg。
        bool stdinClosed = false;
        try
        {
            var closeTask = Task.Run(() =>
            {
                try { _stdin?.Flush(); } catch { }
                try { _stdin?.Close(); } catch { }
                try { _stdin?.Dispose(); } catch { }
            });
            stdinClosed = closeTask.Wait(1500);
            if (!stdinClosed) Diag("stdin close timeout");
        }
        catch { }
        try
        {
            if (_ffmpeg != null && !_ffmpeg.HasExited)
            {
                if (!stdinClosed) { try { _ffmpeg.Kill(true); } catch { } }
                var done = await Task.Run(() => _ffmpeg.WaitForExit(12000)).ConfigureAwait(false);
                if (!done)
                {
                    Diag("ffmpeg exit timeout, killing");
                    try { _ffmpeg.Kill(true); } catch { }
                    try { _ffmpeg.WaitForExit(3000); } catch { }
                }
                else Diag("ffmpeg exited " + _ffmpeg.ExitCode);
            }
        }
        catch (Exception ex) { Diag("ffmpeg wait error: " + ex.Message); }

        RunBounded("audio.Stop", () => _audio?.Stop(TimeSpan.FromSeconds(activeSeconds)), 5000);

        // 收尾前检查系统声轨是否几乎没采到数据（独占全屏/独占音频时 WASAPI 环回会拿不到游戏声音）
        string? warning = null;
        try
        {
            if (_settings.SystemAudioEnabled && HasSystemAudio)
            {
                var sysTrack = _audio?.System?.Track;
                if (sysTrack != null && sysTrack.Rms < 0.0015)
                {
                    warning = Loc.S(
                        "本次几乎没有录到系统声音：若游戏或播放器使用「独占全屏」或「独占音频」，系统声音不会被采集；建议改用「无边框窗口」并确认游戏输出到默认播放设备。",
                        "Almost no system audio was captured. If the game/player uses exclusive fullscreen or exclusive audio, switch to Borderless Window and keep audio on the default output device.");
                }
            }
        }
        catch { }

        // 必须在 mux 之前关闭 WAV（回写文件头中的真实长度），否则 ffmpeg 读到的头仍是 0
        RunBounded("audio.Dispose", () => _audio?.Dispose(), 4000);
        RunBounded("capturer.Dispose", () => _capturer?.Dispose(), 3000);
        _capturer = null;
        Diag($"cleanup done total={sw.ElapsedMilliseconds}ms");

        // 兜底修复 WAV 头（若 audio.Dispose 超时未能回写）
        var sysWav = Path.Combine(TempDir, "sys.wav");
        var micWav = Path.Combine(TempDir, "mic.wav");
        try { if (File.Exists(sysWav)) MediaTools.PatchWavHeader(sysWav); } catch { }
        try { if (File.Exists(micWav)) MediaTools.PatchWavHeader(micWav); } catch { }

        bool hasSys = HasSystemAudio && File.Exists(sysWav) && new FileInfo(sysWav).Length > 44;
        bool hasMic = HasMicAudio && File.Exists(micWav) && new FileInfo(micWav).Length > 44;
        string? err = _lastError ?? VideoError();

        if (frames == 0 || err != null && !File.Exists(VideoTempPath))
        {
            result.Success = false;
            result.Error = err ?? Loc.S("没有采集到任何画面。", "No frames were captured.");
            CleanupTemp(keep: false);
            return result;
        }

        // 安全网：如果录到一半画面写入停滞导致音频明显长于视频轨，按有效视频时长限制输出，
        // 生成音画等长的可播放文件（而不是 0.9 秒画面配 44 秒声音的错位文件）。
        double videoSeconds = frames / (double)Fps;
        double? maxDuration = null;
        try
        {
            double audioSeconds = 0;
            foreach (var w in new[] { sysWav, micWav })
            {
                if (File.Exists(w) && new FileInfo(w).Length > 44)
                    audioSeconds = Math.Max(audioSeconds, (new FileInfo(w).Length - 44) / 192000.0);
            }
            if (videoSeconds > 0.2 && audioSeconds > videoSeconds + 0.75)
            {
                maxDuration = videoSeconds;
                Diag($"audio {audioSeconds:F2}s > video {videoSeconds:F2}s, limiting output to video length");
                var trimNote = Loc.S(
                    $"录制中途画面未能持续写入，已按有效画面时长（{videoSeconds:0.0} 秒）裁剪音频，避免声画错位。",
                    $"Video frames stopped early; output was trimmed to the recorded picture length ({videoSeconds:0.0}s) to keep A/V in sync.");
                warning = string.IsNullOrEmpty(warning) ? trimNote : warning + " " + trimNote;
            }
        }
        catch { }
        result.Warning = warning;

        double videoGb = 0;
        try { videoGb = new FileInfo(VideoTempPath).Length / 1073741824.0; } catch { }
        try
        {
            onStage?.Invoke(videoGb >= 0.5
                ? Loc.S($"正在合并音视频（约 {videoGb:0.0} GB 大文件，通常需要 1~2 分钟，请稍候）…",
                        $"Muxing audio and video (~{videoGb:0.0} GB; this can take 1-2 minutes)…")
                : Loc.S("正在合并音视频…", "Muxing audio and video…"));
        }
        catch { }
        var muxSw = Stopwatch.StartNew();
        Diag($"mux begin video={videoGb:F2}GB dur={videoSeconds:F1}s limit={maxDuration?.ToString("F1") ?? "none"} hasSys={hasSys} hasMic={hasMic} mix={_settings.MixAudioFile}");
        var (ok, muxErr) = await MediaTools.MuxAsync(
            VideoTempPath,
            hasSys ? sysWav : null,
            hasMic ? micWav : null,
            _settings.MixAudioFile,
            FinalPath,
            MixPath,
            maxDurationSeconds: maxDuration).ConfigureAwait(false);
        Diag($"mux ok={ok} in {muxSw.ElapsedMilliseconds}ms err={muxErr}");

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
        result.DurationSeconds = Math.Round(Math.Min(videoSeconds, maxDuration ?? videoSeconds), 2);
        result.SizeBytes = new FileInfo(FinalPath).Length;
        result.Width = Width; result.Height = Height; result.Frames = (int)frames;
        Diag($"stop complete total={sw.ElapsedMilliseconds}ms");
        return result;
    }

    private void CleanupTemp(bool keep)
    {
        PersistSessionLog();
        if (keep) return;
        if (Environment.GetEnvironmentVariable("LITEREC_KEEP_TEMP") == "1") return;
        try { if (Directory.Exists(TempDir)) Directory.Delete(TempDir, true); } catch { }
    }

    /// <summary>把本次会话日志复制到配置目录 logs/last-session.log，临时目录删除后仍可排查问题。</summary>
    private void PersistSessionLog()
    {
        try
        {
            var src = Path.Combine(TempDir, "session.log");
            if (!File.Exists(src)) return;
            var dir = Path.Combine(AppPaths.ConfigDir, "logs");
            Directory.CreateDirectory(dir);
            File.Copy(src, Path.Combine(dir, "last-session.log"), overwrite: true);
        }
        catch { }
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
        try { _writer?.Join(600); } catch { }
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

                // 画面中途停住过的残留录制：音频可能远长于视频，按有效视频时长裁剪，避免恢复出音画错位文件
                double? limit = null;
                try
                {
                    double vdur = await MediaTools.ProbeDurationAsync(video);
                    double adur = 0;
                    if (hasSys) adur = Math.Max(adur, (new FileInfo(sys).Length - 44) / 192000.0);
                    if (hasMic) adur = Math.Max(adur, (new FileInfo(mic).Length - 44) / 192000.0);
                    if (vdur > 0.2 && adur > vdur + 0.75) limit = vdur;
                }
                catch { }
                var (ok, err) = await MediaTools.MuxAsync(video, hasSys ? sys : null, hasMic ? mic : null, false, recoveredPath, null, maxDurationSeconds: limit);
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

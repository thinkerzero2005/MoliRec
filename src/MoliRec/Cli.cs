using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MoliRec;

/// <summary>命令行模式（F5）：供脚本 / 自动化调用，不显示主界面。</summary>
public static class CliRunner
{
    private static string? _logPath;
    private static readonly StringBuilder _log = new();

    private static void Log(string msg)
    {
        var line = $"[{DateTime.Now:HH:mm:ss}] {msg}";
        _log.AppendLine(line);
        try { if (!string.IsNullOrEmpty(_logPath)) File.AppendAllText(_logPath, line + Environment.NewLine, Encoding.UTF8); } catch { }
    }

    private static string? Get(string[] args, string name, string? def = null)
    {
        for (int i = 0; i < args.Length - 1; i++)
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase)) return args[i + 1];
        return def;
    }

    private static bool Has(string[] args, string name)
    {
        foreach (var a in args) if (string.Equals(a, name, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    public static async Task<int> RunAsync(string[] args)
    {
        // args 形如: --cli record ...
        _logPath = Get(args, "--log");
        if (!string.IsNullOrEmpty(_logPath))
        {
            try { File.WriteAllText(_logPath, "", Encoding.UTF8); } catch { }
        }
        string cmd = "help";
        for (int i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], "--cli", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 < args.Length && !args[i + 1].StartsWith("--")) cmd = args[i + 1].ToLowerInvariant();
                break;
            }
        }

        try
        {
            switch (cmd)
            {
                case "record": return await RecordAsync(args);
                case "screenshot": return ScreenshotCmd(args);
                case "recover": return await RecoverCmd();
                case "proctest": return await ProcTestCmd(args);
                case "compress": return await CompressCmd(args);
                case "convert": return await ConvertCmd(args);
                case "version":
                    Log("MoliRec " + typeof(CliRunner).Assembly.GetName().Version);
                    return 0;
                case "uishot":
                    await UiShotAsync(args);
                    return 0;
                default:
                    Log("MoliRec CLI\n  --cli record [--mode full|monitor|window|region] [--monitor N] [--window TITLE] [--rect x,y,w,h]\n" +
                        "               [--fps 30|60] [--quality standard|high|ultra] [--duration SECONDS] [--out FILE]\n" +
                        "               [--no-system] [--no-mic] [--no-cursor] [--mix] [--mic NAME] [--log FILE]\n" +
                        "  --cli screenshot [--rect x,y,w,h] [--out FILE] [--log FILE]\n" +
                        "  --cli recover [--log FILE]\n" +
                        "  --cli compress --in FILE --out FILE [--bitrate 1500] [--height 720] [--log FILE]\n" +
                        "  --cli convert --in FILE --to webm|mkv|m4a|mp3 [--log FILE]");
                    return cmd == "help" ? 0 : 2;
            }
        }
        catch (Exception ex)
        {
            Log("ERROR: " + ex);
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    private static AppSettings CloneSettings()
    {
        var json = JsonSerializer.Serialize(SettingsService.Current);
        return JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();
    }

    private static async Task<int> RecordAsync(string[] args)
    {
        var s = CloneSettings();
        string outPath = Get(args, "--out", "") ?? "";

        if (Get(args, "--fps") is { } fpsStr && int.TryParse(fpsStr, out var fps)) s.Fps = fps == 60 ? 60 : 30;
        if (Get(args, "--quality") is { } q) s.Quality = q;
        if (Get(args, "--capture") is { } capBackend) s.CaptureBackend = capBackend;
        s.RecordCursor = !Has(args, "--no-cursor");
        s.SystemAudioEnabled = !Has(args, "--no-system");
        s.MicrophoneEnabled = !Has(args, "--no-mic");
        s.MixAudioFile = Has(args, "--mix");
        if (Get(args, "--mic") is { } micName) s.MicDeviceName = micName;

        var req = new RecordingRequest();
        string mode = (Get(args, "--mode") ?? "full").ToLowerInvariant();
        switch (mode)
        {
            case "window":
                var title = Get(args, "--window", "") ?? "";
                var hwnd = Native.FindWindowByTitle(title);
                if (hwnd == IntPtr.Zero) { Log("window not found: " + title); return 3; }
                req.Mode = ScopeMode.Window;
                req.WindowHwnd = hwnd;
                break;
            case "region":
                var rectStr = Get(args, "--rect", "") ?? "";
                var rect = IntRect.Parse(rectStr);
                if (!rect.IsValid) { Log("invalid --rect, expected x,y,w,h"); return 3; }
                req.Mode = ScopeMode.Region;
                req.Region = rect;
                req.Monitor = Native.GetMonitorFromPoint(rect.X + rect.W / 2, rect.Y + rect.H / 2);
                break;
            default:
                req.Mode = ScopeMode.Full;
                var mons = Native.GetMonitors();
                int idx = 0;
                if (Get(args, "--monitor") is { } mIdx && int.TryParse(mIdx, out var mi)) idx = Math.Clamp(mi, 0, mons.Count - 1);
                req.Monitor = mons[idx];
                break;
        }

        if (!string.IsNullOrWhiteSpace(outPath)) req.FinalPath = Path.GetFullPath(outPath);

        double duration = 0;
        if (Get(args, "--duration") is { } dStr && double.TryParse(dStr, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var dv)) duration = Math.Max(0, dv);

        Log($"starting record mode={req.Mode} fps={s.Fps} quality={s.Quality} sys={s.SystemAudioEnabled} mic={s.MicrophoneEnabled} mix={s.MixAudioFile}");
        using var session = new RecordingSession(s, req);
        session.Start();
        Log($"capture started {session.Width}x{session.Height} via {session.CaptureBackendUsed}" + (session.CaptureFallbackNote != null ? " (dxgi fallback: " + session.CaptureFallbackNote + ")" : "") + $" -> {session.FinalPath}");

        if (duration > 0)
        {
            // 可按 Ctrl+C 提前结束；--pause-at / --pause-ms 用于自动化验证暂停功能
            using var cts = new CancellationTokenSource();
            ConsoleCancelEventHandler handler = (_, e) => { e.Cancel = true; cts.Cancel(); };
            try { Console.CancelKeyPress += handler; } catch { }
            try
            {
                double pauseAt = double.TryParse(Get(args, "--pause-at", "0"), out var pa) ? pa : 0;
                int pauseMs = int.TryParse(Get(args, "--pause-ms", "0"), out var pm) ? pm : 0;
                if (pauseAt > 0 && pauseMs > 0 && pauseAt < duration)
                {
                    await WaitLoggedAsync(session, pauseAt, cts.Token);
                    session.SetPaused(true);
                    Log($"paused at {pauseAt:0.0}s for {pauseMs}ms");
                    await Task.Delay(pauseMs, cts.Token);
                    session.SetPaused(false);
                    Log("resumed");
                    await WaitLoggedAsync(session, duration - pauseAt, cts.Token);
                }
                else
                {
                    await WaitLoggedAsync(session, duration, cts.Token);
                }
            }
            catch (TaskCanceledException) { Log("cancelled by ctrl+c"); }
            finally { try { Console.CancelKeyPress -= handler; } catch { } }
        }
        else
        {
            Log("recording... press Enter in console (or run without console: 120s max) to stop");
            var read = Task.Run(() => { try { return Console.ReadLine(); } catch { return null; } });
            await Task.WhenAny(read, Task.Delay(TimeSpan.FromSeconds(120)));
        }

        var res = await session.StopAsync();
        if (!string.IsNullOrEmpty(session.ErrorMessage)) Log("writer/error: " + session.ErrorMessage);
        if (res.Success)
        {
            HistoryService.Add(new HistoryEntry
            {
                Path = res.FinalPath!,
                CreatedAt = DateTime.Now,
                DurationSeconds = res.DurationSeconds,
                SizeBytes = res.SizeBytes,
                Kind = "video",
                MixedAudioPath = res.MixedAudioPath,
            });
        }
        var summary = new
        {
            success = res.Success,
            error = res.Error,
            finalPath = res.FinalPath,
            mixedAudioPath = res.MixedAudioPath,
            durationSeconds = res.DurationSeconds,
            sizeBytes = res.SizeBytes,
            width = res.Width,
            height = res.Height,
            fps = res.Fps,
            frames = res.Frames,
            warning = res.Warning,
        };
        var json = JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        Log("result: " + json.Replace("\n", " "));
        try { Console.WriteLine(json); } catch { }
        return res.Success ? 0 : 1;
    }

    private static async Task WaitLoggedAsync(RecordingSession session, double seconds, CancellationToken ct)
    {
        var end = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < end)
        {
            var n = session.TakeNotice();
            if (!string.IsNullOrEmpty(n)) Log("notice: " + n + (session.IsCaptureStalled ? " [capture stalled]" : ""));
            var remain = end - DateTime.UtcNow;
            await Task.Delay(remain < TimeSpan.FromMilliseconds(100) ? (remain > TimeSpan.Zero ? remain : TimeSpan.Zero) : TimeSpan.FromMilliseconds(100), ct);
        }
    }

    private static async Task<int> ProcTestCmd(string[] args)
    {
        int pid = int.TryParse(Get(args, "--pid", "0"), out var p) ? p : 0;
        double dur = double.TryParse(Get(args, "--duration", "8"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : 8;
        string outPath = Get(args, "--out", "") ?? "";
        if (pid <= 0 || string.IsNullOrWhiteSpace(outPath)) { Log("proctest requires --pid and --out"); return 2; }
        var fmt = NAudio.Wave.WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
        var track = new PcmTrack(outPath, fmt);
        try
        {
            var pl = ProcessLoopbackAudio.TryStart(pid, track, null, out string err);
            if (pl == null) { Log("proctest start failed: " + err); return 2; }
            await Task.Delay((int)(Math.Max(0.5, dur) * 1000));
            pl.Dispose();
            track.Close();
            Log($"proctest done pid={pid} dur={dur} rms={track.Rms:F5} frames={track.Frames}");
            return 0;
        }
        catch (Exception ex)
        {
            Log("proctest error: " + ex.Message);
            try { track.Close(); } catch { }
            return 1;
        }
    }

    private static int ScreenshotCmd(string[] args)
    {
        IntRect? rect = null;
        var rectStr = Get(args, "--rect");
        if (!string.IsNullOrWhiteSpace(rectStr)) rect = IntRect.Parse(rectStr);
        string? outPath = Get(args, "--out");
        var path = ScreenshotService.Capture(rect, outPath);
        Log("screenshot saved: " + path);
        try { Console.WriteLine(path); } catch { }
        return 0;
    }

    private static async Task<int> RecoverCmd()
    {
        var files = await RecoveryService.RecoverPendingAsync(Log);
        Log("recovered: " + string.Join("; ", files));
        return 0;
    }

    private static async Task<int> CompressCmd(string[] args)
    {
        var input = Get(args, "--in") ?? throw new ArgumentException("missing --in");
        var output = Get(args, "--out") ?? MediaTools.OutputPathFor(input, "_min.mp4");
        int bitrate = int.TryParse(Get(args, "--bitrate", "1500"), out var b) ? b : 1500;
        int height = int.TryParse(Get(args, "--height", "720"), out var h) ? h : 720;
        Log($"compress {input} -> {output} bitrate={bitrate} height={height}");
        var sw = Stopwatch.StartNew();
        var (ok, err) = await MediaTools.CompressAsync(input, output, bitrate, height);
        Log($"compress ok={ok} in {sw.Elapsed.TotalSeconds:0.0}s {err}");
        try { Console.WriteLine(ok ? output : "ERROR: " + err); } catch { }
        return ok ? 0 : 1;
    }

    private static async Task<int> ConvertCmd(string[] args)
    {
        var input = Get(args, "--in") ?? throw new ArgumentException("missing --in");
        var kind = Get(args, "--to", "mkv");
        var (ok, outPath, err) = await MediaTools.ConvertAsync(input, kind);
        Log($"convert ok={ok} out={outPath} {err}");
        try { Console.WriteLine(ok ? outPath : "ERROR: " + err); } catch { }
        return ok ? 0 : 1;
    }

    /// <summary>界面自检：把某个窗口的界面离屏渲染成 PNG，用于开发时检查排版。</summary>
    private static async Task UiShotAsync(string[] args)
    {
        var outPath = Get(args, "--out");
        var view = (Get(args, "--view") ?? "main").ToLowerInvariant();
        var theme = Get(args, "--theme") ?? "light";
        var lang = Get(args, "--lang") ?? "zh";
        if (string.IsNullOrEmpty(outPath)) throw new ArgumentException("missing --out");
        ThemeService.Apply(theme);
        Loc.SetLanguage(lang);
        Window w;
        switch (view)
        {
            case "settings": w = new SettingsWindow(); break;
            case "history": w = new HistoryWindow(); break;
            case "compress": w = new CompressWindow(null); break;
            default: w = new MainWindow(); break;
        }
        w.WindowStartupLocation = WindowStartupLocation.Manual;
        w.Left = 40; w.Top = 40;
        w.Show();
        await Task.Delay(900);
        w.UpdateLayout();
        int pw = Math.Max(1, (int)Math.Ceiling(w.ActualWidth));
        int ph = Math.Max(1, (int)Math.Ceiling(w.ActualHeight));
        var rtb = new RenderTargetBitmap(pw, ph, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(w);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using (var fs = new FileStream(outPath, FileMode.Create, FileAccess.Write))
            enc.Save(fs);
        Log($"uishot {view} {theme} {lang} -> {outPath} ({pw}x{ph})");
        try { w.Hide(); } catch { }
    }
}

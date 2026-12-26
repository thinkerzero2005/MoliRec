using System.Diagnostics;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MoliRec;

/// <summary>截图（D9）：复用 Windows.Graphics.Capture 单帧抓取，转成 PNG。</summary>
public static class ScreenshotService
{
    public static string Capture(IntRect? regionPhysical, string? outPath = null, AppSettings? settings = null)
    {
        var s = settings ?? SettingsService.Current;
        IntRect r;
        MonitorInfo mon;
        if (regionPhysical is { IsValid: true } rr)
        {
            r = rr;
            mon = Native.GetMonitorFromPoint(r.X + r.W / 2, r.Y + r.H / 2);
        }
        else
        {
            Native.GetCursorPos(out var pt);
            mon = Native.GetMonitorFromPoint(pt.X, pt.Y);
            r = mon.Bounds;
        }

        if (outPath == null)
        {
            var dir = s.SaveDirectory;
            AppPaths.EnsureDir(dir);
            var prefix = string.IsNullOrWhiteSpace(s.FileNamePrefix) ? "茉莉录屏" : s.FileNamePrefix.Trim();
            outPath = Path.Combine(dir, $"{prefix}_shot_{DateTime.Now:yyyyMMdd_HHmmss}.png");
            int n = 1;
            while (File.Exists(outPath))
            {
                outPath = Path.Combine(dir, $"{prefix}_shot_{DateTime.Now:yyyyMMdd_HHmmss}_{n}.png");
                n++;
            }
        }
        else
        {
            AppPaths.EnsureDir(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        }

        byte[]? frame = null;
        int w = 0, h = 0;
        using (var cap = new WgcCapturer())
        {
            cap.Start(mon, IntPtr.Zero, regionPhysical is { IsValid: true } ? regionPhysical : null, captureCursor: false);
            w = cap.OutputWidth; h = cap.OutputHeight;
            var buf = new byte[w * h * 4];
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 3000)
            {
                if (cap.TryGrabFrame(ref buf)) { frame = buf; break; }
                Thread.Sleep(12);
            }
        }
        if (frame == null) throw new InvalidOperationException("截图失败：未能从系统采集到画面帧。");

        var src = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgr32, null, frame, w * 4);
        src.Freeze();
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(src));
        using (var fs = new FileStream(outPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            enc.Save(fs);
        }
        var fi = new FileInfo(outPath);
        HistoryService.Add(new HistoryEntry
        {
            Path = Path.GetFullPath(outPath),
            CreatedAt = DateTime.Now,
            SizeBytes = fi.Length,
            Kind = "screenshot",
        });
        return Path.GetFullPath(outPath);
    }
}

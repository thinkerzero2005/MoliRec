using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace MoliRec;

public static class MediaTools
{
    public static string RequireFfmpeg()
    {
        var p = AppPaths.FfmpegPath;
        if (string.IsNullOrEmpty(p) || !File.Exists(p))
            throw new FileNotFoundException(Loc.S("未找到 ffmpeg.exe，请确认它位于程序目录的 ffmpeg\\ffmpeg.exe。", "ffmpeg.exe was not found. Make sure it is at ffmpeg\\ffmpeg.exe next to the app."));
        return p;
    }

    public static ProcessStartInfo NewPsi(IEnumerable<string> args, bool redirectStdin = false, bool redirectStdout = false)
    {
        var psi = new ProcessStartInfo
        {
            FileName = RequireFfmpeg(),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = redirectStdin,
            RedirectStandardOutput = redirectStdout,
            RedirectStandardError = true,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        return psi;
    }

    // ---------------- 录制：第一段（原始帧 -> 仅视频的分片 MP4） ----------------
    private static readonly object _nvLock = new();
    private static bool? _nvencOk;

    /// <summary>探测随包 ffmpeg 是否可用 NVIDIA NVENC 硬件编码（不依赖 CPU 软编，游戏满载时更稳）。</summary>
    public static bool NvencAvailable
    {
        get
        {
            lock (_nvLock)
            {
                if (_nvencOk.HasValue) return _nvencOk.Value;
                bool ok = false;
                if (Environment.GetEnvironmentVariable("MOLIREC_NO_NVENC") == "1") { _nvencOk = false; return false; }
                try
                {
                    var psi = NewPsi(new[]
                    {
                        "-hide_banner", "-loglevel", "error", "-f", "lavfi",
                        "-i", "color=c=black:s=320x240:r=10:d=0.5", "-frames:v", "2",
                        "-c:v", "h264_nvenc", "-preset", "p4", "-f", "null", "-"
                    });
                    using var p = Process.Start(psi);
                    if (p != null)
                    {
                        if (!p.WaitForExit(4000)) { try { p.Kill(true); } catch { } }
                        else ok = p.ExitCode == 0;
                    }
                }
                catch { ok = false; }
                _nvencOk = ok;
                return ok;
            }
        }
    }

    public static ProcessStartInfo CreateVideoEncoderArgs(string tempVideo, int w, int h, int fps, int crf, string preset)
    {
        var a = new List<string>
        {
            "-hide_banner", "-y", "-loglevel", "error",
            "-f", "rawvideo", "-pixel_format", "bgra", "-video_size", $"{w}x{h}", "-framerate", fps.ToString(),
            "-i", "pipe:0",
            "-an",
            "-vf", "format=yuv420p",
        };
        if (NvencAvailable)
        {
            // 硬件编码：大幅降低 CPU 占用，避免游戏/其它程序占满 CPU 时编码跟不上导致丢帧或写阻塞
            int cq = crf <= 19 ? crf + 1 : crf;
            a.AddRange(new[]
            {
                "-c:v", "h264_nvenc", "-preset", "p4", "-rc", "vbr", "-cq", cq.ToString(), "-b:v", "0",
                "-g", (fps * 2).ToString(), "-pix_fmt", "yuv420p",
            });
        }
        else
        {
            a.AddRange(new[]
            {
                "-c:v", "libx264", "-preset", preset, "-crf", crf.ToString(), "-g", (fps * 2).ToString(),
                "-pix_fmt", "yuv420p",
            });
        }
        a.AddRange(new[] { "-movflags", "+frag_keyframe+empty_moov+default_base_moof", "-f", "mp4", tempVideo });
        return NewPsi(a, redirectStdin: true);
    }

    // ---------------- 录制收尾 / 恢复：合并为最终 MP4（可选第二输出混合音频） ----------------
    public static async Task<(bool ok, string error)> MuxAsync(string videoPath, string? sysWav, string? micWav, bool mix, string finalPath, string? mixPath, CancellationToken ct = default, double? maxDurationSeconds = null)
    {
        // 先写到同目录的隐藏 .saving 临时文件，全部成功后再改名成正式文件：
        // 即使保存超时/程序退出/进程被强杀，也不会留下一个看似正常、实际无法播放的半成品 mp4 占用几 GB。
        static string PartPath(string p)
        {
            var dir = Path.GetDirectoryName(p) ?? ".";
            return Path.Combine(dir, "." + Path.GetFileNameWithoutExtension(p) + ".saving" + Path.GetExtension(p));
        }
        var partFinal = PartPath(finalPath);
        var partMix = !string.IsNullOrEmpty(mixPath) ? PartPath(mixPath!) : null;
        try { if (File.Exists(partFinal)) File.Delete(partFinal); } catch { }
        try { if (partMix != null && File.Exists(partMix)) File.Delete(partMix); } catch { }

        var args = new List<string> { "-hide_banner", "-y", "-loglevel", "error", "-i", videoPath };
        var audios = new List<string>();
        if (!string.IsNullOrEmpty(sysWav) && File.Exists(sysWav) && new FileInfo(sysWav).Length > 44) audios.Add(sysWav);
        if (!string.IsNullOrEmpty(micWav) && File.Exists(micWav) && new FileInfo(micWav).Length > 44) audios.Add(micWav);
        for (int i = 0; i < audios.Count; i++) { args.Add("-i"); args.Add(audios[i]); }

        bool wantMix = mix && !string.IsNullOrEmpty(mixPath) && audios.Count >= 1;

        // 大文件（视频 > 800MB）跳过 +faststart：它需要把几 GB 数据整体搬移一遍，长录像会明显拖慢保存；
        // 成片本地播放/上传不受影响。小文件保持 faststart 便于在线预览。
        bool faststart = false;
        try { faststart = new FileInfo(videoPath).Length < 800L * 1024 * 1024; } catch { }

        if (wantMix && audios.Count >= 2 && audios.Count == 2)
        {
            args.AddRange(new[]
            {
                "-filter_complex", "[1:a]volume=2.0[a1];[2:a]volume=2.0[a2];[a1][a2]amix=inputs=2:duration=longest:dropout_transition=0[mix]"
            });
        }

        // 输出 1：最终 MP4（先写 .saving）
        args.AddRange(new[] { "-map", "0:v:0" });
        if (audios.Count >= 1) args.AddRange(new[] { "-map", "1:a:0" });
        if (audios.Count >= 2) args.AddRange(new[] { "-map", "2:a:0" });
        args.AddRange(new[] { "-c:v", "copy" });
        if (audios.Count >= 1) args.AddRange(new[] { "-c:a", "aac", "-b:a", "192k", "-ar", "48000", "-ac", "2" });
        if (maxDurationSeconds is > 0) args.AddRange(new[] { "-t", maxDurationSeconds.Value.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) });
        if (faststart) args.AddRange(new[] { "-movflags", "+faststart" });
        args.Add(partFinal);

        // 输出 2：额外的混合音频文件
        if (wantMix)
        {
            if (audios.Count >= 2)
                args.AddRange(new[] { "-map", "[mix]" });
            else
                args.AddRange(new[] { "-map", "1:a:0" });
            if (maxDurationSeconds is > 0) args.AddRange(new[] { "-t", maxDurationSeconds.Value.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) });
            args.AddRange(new[] { "-c:a", "aac", "-b:a", "192k", "-ar", "48000", "-ac", "2" });
            if (faststart) args.AddRange(new[] { "-movflags", "+faststart" });
            args.Add(partMix!);
        }

        var (code, err) = await RunAsync(NewPsi(args), ct).ConfigureAwait(false);
        bool ok = false;
        try
        {
            ok = code == 0 && File.Exists(partFinal) && new FileInfo(partFinal).Length > 0;
            if (ok)
            {
                File.Move(partFinal, finalPath, overwrite: true);
                if (wantMix && partMix != null && File.Exists(partMix))
                    File.Move(partMix, mixPath!, overwrite: true);
            }
        }
        catch (Exception ex)
        {
            ok = false;
            err = (err + " " + ex.Message).Trim();
        }
        if (ok) return (true, "");
        try { if (File.Exists(partFinal)) File.Delete(partFinal); } catch { }
        try { if (partMix != null && File.Exists(partMix)) File.Delete(partMix); } catch { }
        return (false, string.IsNullOrWhiteSpace(err) ? $"ffmpeg exit code {code}" : err.Trim());
    }

    public static async Task<(int code, string stderr)> RunAsync(ProcessStartInfo psi, CancellationToken ct = default)
    {
        try
        {
            using var p = new Process { StartInfo = psi };
            var sb = new StringBuilder();
            p.ErrorDataReceived += (_, e) => { if (e.Data != null) { lock (sb) { if (sb.Length < 8000) sb.AppendLine(e.Data); } } };
            p.Start();
            p.BeginErrorReadLine();
            await p.WaitForExitAsync(ct).ConfigureAwait(false);
            return (p.ExitCode, sb.ToString());
        }
        catch (OperationCanceledException) { return (-1, "cancelled"); }
        catch (Exception ex) { return (-1, ex.Message); }
    }

    public static async Task<(int code, string stderr)> RunArgsAsync(IEnumerable<string> args, CancellationToken ct = default)
    {
        return await RunAsync(NewPsi(args), ct).ConfigureAwait(false);
    }

    // 读取媒体时长（秒）；取不到时返回 0。仅用于历史列表展示与压缩/导出后的记录。
    public static async Task<double> ProbeDurationAsync(string path, CancellationToken ct = default)
    {
        try
        {
            var (_, err) = await RunArgsAsync(new[] { "-hide_banner", "-i", path }, ct).ConfigureAwait(false);
            var m = System.Text.RegularExpressions.Regex.Match(err, @"Duration:\s*(\d+):(\d+):(\d+(?:\.\d+)?)");
            if (m.Success)
                return int.Parse(m.Groups[1].Value) * 3600 + int.Parse(m.Groups[2].Value) * 60
                     + double.Parse(m.Groups[3].Value, System.Globalization.CultureInfo.InvariantCulture);
        }
        catch { }
        return 0;
    }

    // 统计输入文件里的音轨数量（解析 ffmpeg -i 的流信息；ffmpeg 不带输出时会返回非 0，但流信息仍写入 stderr）
    private static async Task<int> CountAudioStreamsAsync(string input, CancellationToken ct = default)
    {
        var (_, err) = await RunArgsAsync(new[] { "-hide_banner", "-i", input }, ct).ConfigureAwait(false);
        int n = 0;
        foreach (var line in err.Split('\n'))
            if (line.Contains("Stream #") && line.Contains("Audio:")) n++;
        return n;
    }

    // ---------------- 压缩码率（方便网络传输） ----------------
    public static async Task<(bool ok, string error)> CompressAsync(string input, string output, int bitrateKbps, int height, CancellationToken ct = default)
    {
        var args = new List<string> { "-hide_banner", "-y", "-loglevel", "error", "-i", input };
        // 目标高度大于源视频高度时不放大（例如 550p 的素材选 720p 预设，保持原分辨率）
        if (height > 0) args.AddRange(new[] { "-vf", $"scale=-2:'min(ih,{height})'" });
        // 显式映射全部音轨（系统声 + 麦克风）；不写 -map 时 ffmpeg 默认只挑一条，第二条会被丢掉
        args.AddRange(new[] { "-map", "0:v:0?", "-map", "0:a?" });
        args.AddRange(new[]
        {
            "-c:v", "libx264", "-preset", "medium",
            "-b:v", $"{bitrateKbps}k", "-maxrate", $"{(int)(bitrateKbps * 1.2)}k", "-bufsize", $"{(int)(bitrateKbps * 2)}k",
            "-pix_fmt", "yuv420p",
            "-c:a", "aac", "-b:a", "128k", "-ar", "48000", "-ac", "2",
            "-movflags", "+faststart", output,
        });
        var (code, err) = await RunArgsAsync(args, ct).ConfigureAwait(false);
        if (code == 0 && File.Exists(output) && new FileInfo(output).Length > 0) return (true, "");
        return (false, string.IsNullOrWhiteSpace(err) ? $"ffmpeg exit code {code}" : err.Trim());
    }

    // ---------------- 其他格式导出 ----------------
    public static string OutputPathFor(string input, string ext)
    {
        var dir = Path.GetDirectoryName(input) ?? "";
        var baseName = Path.GetFileNameWithoutExtension(input);
        var outPath = Path.Combine(dir, baseName + ext);
        int n = 1;
        while (File.Exists(outPath))
        {
            outPath = Path.Combine(dir, $"{baseName}_{n}{ext}");
            n++;
        }
        return outPath;
    }

    public static async Task<(bool ok, string outPath, string error)> ConvertAsync(string input, string kind, CancellationToken ct = default)
    {
        string ext = kind switch { "webm" => ".webm", "mkv" => ".mkv", "m4a" => ".m4a", "mp3" => ".mp3", _ => ".mp4" };
        var output = OutputPathFor(input, ext);
        var args = new List<string> { "-hide_banner", "-y", "-loglevel", "error", "-i", input };
        switch (kind)
        {
            case "webm":
                // 保留全部音轨（系统声 + 麦克风）；不写 -map 时 ffmpeg 默认只留一条音轨
                args.AddRange(new[] { "-map", "0:v:0?", "-map", "0:a?" });
                args.AddRange(new[] { "-c:v", "libvpx-vp9", "-b:v", "0", "-crf", "34", "-row-mt", "1", "-cpu-used", "5", "-deadline", "good", "-c:a", "libopus", "-b:a", "128k", output });
                break;
            case "mkv":
                args.AddRange(new[] { "-map", "0:v:0?", "-map", "0:a?", "-c", "copy", output });
                break;
            case "m4a":
            case "mp3":
                {
                    // 纯音频导出：多条音轨（系统声 + 麦克风）时混合为一条，单音轨时直接转码
                    int audioCount = await CountAudioStreamsAsync(input, ct).ConfigureAwait(false);
                    if (audioCount >= 2)
                    {
                        var fc = new StringBuilder();
                        var labels = new StringBuilder();
                        for (int i = 0; i < audioCount; i++)
                        {
                            fc.Append($"[0:a:{i}]volume=2.0[a{i}];");
                            labels.Append($"[a{i}]");
                        }
                        // 与录制时“额外输出混合音频”一致：amix 自带 1/n 衰减，先放大 2 倍补偿
                        fc.Append(labels).Append($"amix=inputs={audioCount}:duration=longest:dropout_transition=0[mix]");
                        args.AddRange(new[] { "-filter_complex", fc.ToString(), "-map", "[mix]" });
                    }
                    else
                    {
                        args.AddRange(new[] { "-vn", "-map", "0:a:0?" });
                    }
                    if (kind == "m4a")
                        args.AddRange(new[] { "-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart", output });
                    else
                        args.AddRange(new[] { "-c:a", "libmp3lame", "-b:a", "192k", output });
                }
                break;
            default:
                return (false, output, "unsupported format");
        }
        var (code, err) = await RunArgsAsync(args, ct).ConfigureAwait(false);
        if (code == 0 && File.Exists(output) && new FileInfo(output).Length > 0) return (true, output, "");
        return (false, output, string.IsNullOrWhiteSpace(err) ? $"ffmpeg exit code {code}" : err.Trim());
    }

    // ---------------- 修复 WAV 头（异常退出后恢复用） ----------------
    public static void PatchWavHeader(string wavPath)
    {
        if (!File.Exists(wavPath)) return;
        long len = new FileInfo(wavPath).Length;
        if (len <= 44) return;
        long dataLen = len - 44;
        using var fs = new FileStream(wavPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        using var bw = new BinaryWriter(fs, Encoding.ASCII, leaveOpen: true);
        bw.Write(Encoding.ASCII.GetBytes("RIFF"));
        bw.Write((uint)(36 + dataLen));
        bw.Write(Encoding.ASCII.GetBytes("WAVE"));
        bw.Write(Encoding.ASCII.GetBytes("fmt "));
        bw.Write((uint)16);
        bw.Write((ushort)1);
        bw.Write((ushort)2);
        bw.Write((uint)48000);
        bw.Write((uint)(48000 * 4));
        bw.Write((ushort)4);
        bw.Write((ushort)16);
        bw.Write(Encoding.ASCII.GetBytes("data"));
        bw.Write((uint)dataLen);
    }

    public static string FormatSize(long bytes)
    {
        if (bytes >= 1L << 30) return $"{bytes / (double)(1L << 30):0.00} GB";
        if (bytes >= 1L << 20) return $"{bytes / (double)(1L << 20):0.0} MB";
        if (bytes >= 1L << 10) return $"{bytes / 1024.0:0} KB";
        return $"{bytes} B";
    }

    public static string FormatDuration(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes:00}:{t.Seconds:00}";
    }
}

public static class UpdateChecker
{
    public static async Task<(bool ok, bool hasUpdate, string message, string url)> CheckAsync(string repo, Version current)
    {
        if (string.IsNullOrWhiteSpace(repo))
            return (false, false, Loc.S("未配置 GitHub 仓库（例如 ThinkerZero2005/MoliRec），暂时无法检查更新。", "No GitHub repo configured (e.g. ThinkerZero2005/MoliRec)."), "");
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("MoliRec-UpdateChecker");
            var url = $"https://api.github.com/repos/{repo.Trim().Trim('/')}/releases/latest";
            var resp = await http.GetAsync(url).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return (false, false, Loc.S($"查询失败：GitHub 返回 {(int)resp.StatusCode}（仓库或 Releases 可能还不存在）", $"Check failed: GitHub returned {(int)resp.StatusCode}."), "");
            var json = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var tag = doc.RootElement.TryGetProperty("tag_name", out var t) ? t.GetString() ?? "" : "";
            var html = doc.RootElement.TryGetProperty("html_url", out var h) ? h.GetString() ?? "" : "";
            var verText = tag.TrimStart('v', 'V');
            if (Version.TryParse(verText.Split('-')[0], out var latest) && latest > current)
                return (true, true, Loc.S($"发现新版本 {tag}（当前 {current}）。", $"New version {tag} available (current {current})."), html);
            if (!Version.TryParse(verText.Split('-')[0], out _))
                return (true, false, Loc.S($"已是最新（最新发布：{tag}）。", $"Up to date (latest release: {tag})."), html);
            return (true, false, Loc.S($"已是最新版本 {current}。", $"You are on the latest version {current}."), html);
        }
        catch (Exception ex)
        {
            return (false, false, Loc.S("检查更新失败：", "Update check failed: ") + ex.Message, "");
        }
    }
}

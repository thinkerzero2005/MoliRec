using System.IO;
using System.Text.Json;

namespace MoliRec;

public static class AppPaths
{
    public static string ExeDir => AppContext.BaseDirectory.TrimEnd('\\');

    private static string? _configDir;
    public static string ConfigDir
    {
        get
        {
            if (_configDir != null) return _configDir;
            // 便携优先：程序目录可写则配置随程序走
            try
            {
                var probe = Path.Combine(ExeDir, ".write_test");
                File.WriteAllText(probe, "ok");
                File.Delete(probe);
                _configDir = ExeDir;
            }
            catch
            {
                var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                var dir = Path.Combine(appData, "MoliRec");
                // 从旧工作名 LiteRec 迁移一次配置（仅当新目录不存在时，旧目录保持不动）
                try
                {
                    var old = Path.Combine(appData, "LiteRec");
                    if (!Directory.Exists(dir) && Directory.Exists(old))
                    {
                        Directory.CreateDirectory(dir);
                        foreach (var name in new[] { "settings.json", "history.json" })
                        {
                            var src = Path.Combine(old, name);
                            if (File.Exists(src)) File.Copy(src, Path.Combine(dir, name));
                        }
                    }
                }
                catch { }
                Directory.CreateDirectory(dir);
                _configDir = dir;
            }
            return _configDir;
        }
    }

    public static string SettingsFile => Path.Combine(ConfigDir, "settings.json");
    public static string HistoryFile => Path.Combine(ConfigDir, "history.json");
    public static string TempRoot => Path.Combine(ConfigDir, "temp");

    public static string DefaultSaveDirectory
    {
        get
        {
            var v = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
            if (string.IsNullOrEmpty(v)) v = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            return Path.Combine(v, "茉莉录屏");
        }
    }

    private static string? _ffmpeg;
    public static string? FfmpegPath
    {
        get
        {
            if (_ffmpeg != null && File.Exists(_ffmpeg)) return _ffmpeg;
            var candidates = new List<string>();
            candidates.Add(Path.Combine(ExeDir, "ffmpeg", "ffmpeg.exe"));
            candidates.Add(Path.Combine(ExeDir, "tools", "ffmpeg", "ffmpeg.exe"));
            // 开发目录：向上找 tools\ffmpeg\ffmpeg.exe
            var d = new DirectoryInfo(ExeDir);
            for (int i = 0; i < 8 && d != null; i++, d = d.Parent)
            {
                candidates.Add(Path.Combine(d.FullName, "tools", "ffmpeg", "ffmpeg.exe"));
                candidates.Add(Path.Combine(d.FullName, "ffmpeg", "ffmpeg.exe"));
            }
            foreach (var c in candidates)
            {
                if (File.Exists(c)) { _ffmpeg = c; return _ffmpeg; }
            }
            var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (var dir in pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    var p = Path.Combine(dir.Trim(), "ffmpeg.exe");
                    if (File.Exists(p)) { _ffmpeg = p; return _ffmpeg; }
                }
                catch { }
            }
            return null;
        }
    }

    public static void EnsureDir(string dir)
    {
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
    }
}

public static class SettingsService
{
    public static AppSettings Current { get; private set; } = new();

    public static void Load()
    {
        try
        {
            if (File.Exists(AppPaths.SettingsFile))
            {
                var s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(AppPaths.SettingsFile), JsonOpts);
                if (s != null) Current = s;
            }
        }
        catch { Current = new AppSettings(); }
        Normalize(Current);
    }

    public static void Save()
    {
        try
        {
            Normalize(Current);
            AppPaths.EnsureDir(AppPaths.ConfigDir);
            File.WriteAllText(AppPaths.SettingsFile, JsonSerializer.Serialize(Current, JsonOpts));
        }
        catch { }
    }

    private static void Normalize(AppSettings s)
    {
        if (string.IsNullOrWhiteSpace(s.SaveDirectory)) s.SaveDirectory = AppPaths.DefaultSaveDirectory;
        if (s.Fps != 30 && s.Fps != 60) s.Fps = 30;
        if (s.Quality != "standard" && s.Quality != "high" && s.Quality != "ultra") s.Quality = "high";
        if (s.CountdownSeconds < 0 || s.CountdownSeconds > 10) s.CountdownSeconds = 3;
        s.SystemVolume = Math.Clamp(s.SystemVolume, 0, 2);
        s.MicVolume = Math.Clamp(s.MicVolume, 0, 2);
        if (s.Language != "en") s.Language = "zh";
        if (s.Theme != "light" && s.Theme != "dark") s.Theme = "system";
        if (s.HotkeyToggle == null) s.HotkeyToggle = "Ctrl+Alt+R";
        if (s.HotkeyPause == null) s.HotkeyPause = "Ctrl+Alt+P";
        if (s.HotkeyStop == null) s.HotkeyStop = "Ctrl+Alt+S";
    }

    public static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
}

public static class HistoryService
{
    public static List<HistoryEntry> Entries { get; private set; } = new();

    public static void Load()
    {
        try
        {
            if (File.Exists(AppPaths.HistoryFile))
                Entries = JsonSerializer.Deserialize<List<HistoryEntry>>(File.ReadAllText(AppPaths.HistoryFile), SettingsService.JsonOpts) ?? new();
        }
        catch { Entries = new(); }
    }

    public static void Save()
    {
        try
        {
            AppPaths.EnsureDir(AppPaths.ConfigDir);
            File.WriteAllText(AppPaths.HistoryFile, JsonSerializer.Serialize(Entries, SettingsService.JsonOpts));
        }
        catch { }
    }

    public static void Add(HistoryEntry e)
    {
        Entries.RemoveAll(x => string.Equals(x.Path, e.Path, StringComparison.OrdinalIgnoreCase));
        Entries.Insert(0, e);
        if (Entries.Count > 500) Entries.RemoveRange(500, Entries.Count - 500);
        Save();
    }

    public static void Remove(string path)
    {
        Entries.RemoveAll(x => string.Equals(x.Path, path, StringComparison.OrdinalIgnoreCase));
        Save();
    }
}

using System.Text.Json.Serialization;

namespace MoliRec;

public enum ScopeMode { Full, Window, Region }

public struct IntRect
{
    public int X, Y, W, H;
    public IntRect(int x, int y, int w, int h) { X = x; Y = y; W = w; H = h; }
    public bool IsValid => W > 0 && H > 0;
    public override string ToString() => $"{X},{Y},{W},{H}";
    public static IntRect Parse(string s)
    {
        var p = s.Split(',');
        if (p.Length == 4 && int.TryParse(p[0], out var x) && int.TryParse(p[1], out var y) && int.TryParse(p[2], out var w) && int.TryParse(p[3], out var h))
            return new IntRect(x, y, w, h);
        return new IntRect(0, 0, 0, 0);
    }
}

public class MonitorInfo
{
    public IntPtr HMonitor { get; set; }
    public string DeviceName { get; set; } = "";
    public IntRect Bounds { get; set; }
    public bool IsPrimary { get; set; }
    public string DisplayLabel => $"{DeviceName}  {Bounds.W}x{Bounds.H}" + (IsPrimary ? "  (主屏 / Primary)" : "");
}

public class AppSettings
{
    public string SaveDirectory { get; set; } = "";
    public string FileNamePrefix { get; set; } = "茉莉录屏";
    public int Fps { get; set; } = 30;
    public string Quality { get; set; } = "high"; // standard | high | ultra
    /// <summary>帧采集后端：wgc = 标准 Windows.Graphics.Capture；dxgi = 兼容模式（DXGI 桌面复制，部分全屏独占游戏可用，不支持窗口录制/鼠标指针）。</summary>
    public string CaptureBackend { get; set; } = "wgc";
    public bool RecordCursor { get; set; } = true;
    public int CountdownSeconds { get; set; } = 3;
    public bool SystemAudioEnabled { get; set; } = true;
    public double SystemVolume { get; set; } = 1.0;
    public bool MicrophoneEnabled { get; set; } = true;
    public string MicDeviceName { get; set; } = "";
    public double MicVolume { get; set; } = 1.0;
    public bool MixAudioFile { get; set; } = false;
    public string HotkeyToggle { get; set; } = "Ctrl+Alt+R";
    public string HotkeyPause { get; set; } = "Ctrl+Alt+P";
    public string HotkeyStop { get; set; } = "Ctrl+Alt+S";
    public string Language { get; set; } = "zh";
    public string Theme { get; set; } = "system"; // system | light | dark
    public bool AutoOpenFolder { get; set; } = true;
    public string LastMode { get; set; } = "full";
    public int LastMonitorIndex { get; set; } = 0;
    public int LastRegionX { get; set; } = -1;
    public int LastRegionY { get; set; } = -1;
    public int LastRegionW { get; set; } = 0;
    public int LastRegionH { get; set; } = 0;
    public string LastWindowTitle { get; set; } = "";
    public string LastWindowProcess { get; set; } = "";
    public bool CameraEnabled { get; set; } = false;
    public bool CameraCircle { get; set; } = true;
    public bool MagnifierEnabled { get; set; } = false;
    public string GitHubRepo { get; set; } = "ThinkerZero2005/MoliRec";
    public bool HotkeysEnabled { get; set; } = true;

    public (int crf, string preset) VideoParams => Quality switch
    {
        "standard" => (28, "veryfast"),
        "ultra" => (18, "fast"),
        _ => (23, "veryfast"),
    };
}

public class HistoryEntry
{
    public string Path { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.Now;
    public double DurationSeconds { get; set; }
    public long SizeBytes { get; set; }
    public string Kind { get; set; } = "video"; // video | screenshot
    public string? MixedAudioPath { get; set; }
    public string? Note { get; set; }
}

public class WindowCandidate
{
    public IntPtr Hwnd { get; set; }
    public string Title { get; set; } = "";
    public string ProcessName { get; set; } = "";
    public override string ToString() => $"{Title}  —  {ProcessName}";
}

public class SessionMeta
{
    public DateTime StartedAt { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public int Fps { get; set; }
    public bool HasSystem { get; set; }
    public bool HasMic { get; set; }
    public bool Mix { get; set; }
    public bool Paused { get; set; }
    public string FinalPath { get; set; } = "";
}

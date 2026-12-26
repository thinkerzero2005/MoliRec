using System.Runtime.InteropServices;
using System.Text;

namespace MoliRec;

public static class Native
{
    // ---------- Monitors ----------
    [StructLayout(LayoutKind.Sequential)]
    public struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct MONITORINFOEX
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szDevice;
    }

    public delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdc, ref RECT lprcMonitor, IntPtr dwData);

    [DllImport("user32.dll")]
    public static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFOEX lpmi);

    [DllImport("user32.dll")]
    public static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

    [DllImport("user32.dll")]
    public static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT { public int X, Y; public POINT(int x, int y) { X = x; Y = y; } }

    public static List<MonitorInfo> GetMonitors()
    {
        var list = new List<MonitorInfo>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMon, IntPtr hdc, ref RECT rc, IntPtr data) =>
        {
            var mi = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
            if (GetMonitorInfo(hMon, ref mi))
            {
                list.Add(new MonitorInfo
                {
                    HMonitor = hMon,
                    DeviceName = mi.szDevice ?? "",
                    Bounds = new IntRect(mi.rcMonitor.Left, mi.rcMonitor.Top, mi.rcMonitor.Right - mi.rcMonitor.Left, mi.rcMonitor.Bottom - mi.rcMonitor.Top),
                    IsPrimary = (mi.dwFlags & 1) != 0,
                });
            }
            return true;
        }, IntPtr.Zero);
        return list;
    }

    public static MonitorInfo GetMonitorFromPoint(int x, int y)
    {
        var h = MonitorFromPoint(new POINT(x, y), 2); // MONITOR_DEFAULTTONEAREST
        var mons = GetMonitors();
        return mons.FirstOrDefault(m => m.HMonitor == h) ?? mons.FirstOrDefault(m => m.IsPrimary) ?? mons[0];
    }

    // ---------- Windows ----------
    public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowTextLength(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
    [DllImport("user32.dll")] public static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);
    [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

    public static List<WindowCandidate> GetTopWindows()
    {
        var result = new List<WindowCandidate>();
        uint myPid = (uint)Environment.ProcessId;
        EnumWindows((hWnd, lParam) =>
        {
            if (!IsWindowVisible(hWnd)) return true;
            if (GetWindowTextLength(hWnd) == 0) return true;
            var ex = GetWindowLongPtr(hWnd, -20).ToInt64();
            if ((ex & 0x00000080) != 0) return true; // WS_EX_TOOLWINDOW
            GetWindowThreadProcessId(hWnd, out var pid);
            if (pid == myPid) return true;
            try
            {
                DwmGetWindowAttribute(hWnd, 14, out var cloaked, sizeof(int));
                if (cloaked != 0) return true;
            }
            catch { }
            var sb = new StringBuilder(512);
            GetWindowText(hWnd, sb, sb.Capacity);
            var title = sb.ToString().Trim();
            if (title.Length == 0) return true;
            string proc = "";
            try { proc = System.Diagnostics.Process.GetProcessById((int)pid).ProcessName; } catch { }
            result.Add(new WindowCandidate { Hwnd = hWnd, Title = title, ProcessName = proc });
            return true;
        }, IntPtr.Zero);
        return result;
    }

    public static IntPtr FindWindowByTitle(string titlePart)
    {
        IntPtr found = IntPtr.Zero;
        EnumWindows((hWnd, lParam) =>
        {
            if (!IsWindowVisible(hWnd)) return true;
            var sb = new StringBuilder(512);
            GetWindowText(hWnd, sb, sb.Capacity);
            var t = sb.ToString();
            if (t.Contains(titlePart, StringComparison.OrdinalIgnoreCase)) { found = hWnd; return false; }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    // ---------- Window style / affinity / positioning ----------
    [DllImport("user32.dll")] public static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);
    public const uint WDA_NONE = 0x0, WDA_MONITOR = 0x1, WDA_EXCLUDEFROMCAPTURE = 0x11;

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
    public static readonly IntPtr HWND_TOPMOST = new(-1);
    public const uint SWP_NOACTIVATE = 0x0010, SWP_SHOWWINDOW = 0x0040, SWP_NOSIZE = 0x0001, SWP_NOMOVE = 0x0002;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr")]
    public static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr")]
    public static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);
    public const int GWL_EXSTYLE = -20;
    public const long WS_EX_TRANSPARENT = 0x20, WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x08000000, WS_EX_TOPMOST = 0x8;

    public static void MakeClickThrough(IntPtr hwnd)
    {
        var ex = GetWindowLongPtr64(hwnd, GWL_EXSTYLE).ToInt64();
        ex |= WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW;
        SetWindowLongPtr64(hwnd, GWL_EXSTYLE, new IntPtr(ex));
    }

    // ---------- Cursor ----------
    [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT lpPoint);

    // ---------- Console attach for CLI ----------
    [DllImport("kernel32.dll")] public static extern bool AttachConsole(int dwProcessId);
    [DllImport("kernel32.dll")] public static extern bool FreeConsole();

    // ---------- DPI ----------
    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr hwnd);

    // ---------- DWM rounded corners (Win11) ----------
    [DllImport("dwmapi.dll")] public static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    public static void TryRoundCorners(IntPtr hwnd)
    {
        try
        {
            int pref = 2; // DWMWCP_ROUND
            DwmSetWindowAttribute(hwnd, 33, ref pref, sizeof(int));
        }
        catch { }
    }

    // ---------- 采集断流/全屏判定（用于避免独占全屏抓不到画面时声画错位） ----------
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);
    [DllImport("user32.dll")] public static extern bool IsZoomed(IntPtr hWnd);

    private static readonly HashSet<string> FullscreenNonGameProcs = new(StringComparer.OrdinalIgnoreCase)
    {
        // 这些程序全屏但通常不是“独占全屏游戏”：演示文稿、浏览器、播放器、系统外壳。
        // 它们画面静止时不应触发自动暂停（例如全屏放 PPT 讲解、看静态网页）。
        "explorer", "ApplicationFrameHost", "SystemSettings", "ShellExperienceHost", "SearchHost",
        "msedge", "chrome", "firefox", "opera", "iexplore", "360se", "360chrome", "qqbrowser", "brave", "vivaldi",
        "POWERPNT", "wpp", "wpsoffice", "wps", "et", "Acrobat", "AcroRd32", "AcroCEF", "SumatraPDF", "FoxitPDFReader", "FoxitPDFEditor",
        "Video.UI", "Music.UI", "Microsoft.Media.Player", "PotPlayerMini64", "PotPlayerMini", "PotPlayer", "vlc", "wmplayer", "mpv",
        "WorkBuddy-app", "WorkBuddy", "Code", "devenv",
    };

    /// <summary>
    /// 判断前台是否像“全屏游戏/独占全屏应用”：窗口不是最大化普通窗口、没有标题栏、覆盖所在显示器 ≥95%，
    /// 且进程不在演示/浏览器/播放器排除名单里。用于在抓屏断流时决定是否自动暂停音画时间线。
    /// </summary>
    public static bool IsForegroundExclusiveLike() => IsForegroundExclusiveLike(out _);

    /// <summary>同上，并返回该前台窗口所属进程 PID（非全屏类返回 0）。</summary>
    public static bool IsForegroundExclusiveLike(out int pid)
    {
        pid = 0;
        try
        {
            var h = GetForegroundWindow();
            if (h == IntPtr.Zero) return false;
            if (IsZoomed(h)) return false; // 最大化窗口（带标题栏）不是独占全屏
            var sb = new StringBuilder(128);
            GetClassName(h, sb, sb.Capacity);
            var cls = sb.ToString();
            if (cls is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" || cls.StartsWith("ApplicationManager_", StringComparison.Ordinal))
                return false;
            long style = GetWindowLongPtr(h, -16).ToInt64();
            if ((style & 0x00C00000L) == 0x00C00000L) return false; // 有标题栏 = 普通窗口
            if (!GetWindowRect(h, out var r)) return false;
            int w = r.Right - r.Left, hh = r.Bottom - r.Top;
            if (w <= 0 || hh <= 0) return false;
            var hMon = MonitorFromWindow(h, 2);
            var mi = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
            if (!GetMonitorInfo(hMon, ref mi)) return false;
            int mw = mi.rcMonitor.Right - mi.rcMonitor.Left, mh = mi.rcMonitor.Bottom - mi.rcMonitor.Top;
            if (mw <= 0 || mh <= 0) return false;
            if (w < mw * 0.95 || hh < mh * 0.95) return false;
            GetWindowThreadProcessId(h, out var wpid);
            if (wpid == (uint)Environment.ProcessId) return false;
            string proc = "";
            try { proc = System.Diagnostics.Process.GetProcessById((int)wpid).ProcessName; } catch { }
            if (proc.Length > 0 && FullscreenNonGameProcs.Contains(proc)) return false;
            pid = (int)wpid;
            return true;
        }
        catch { pid = 0; return false; }
    }
}

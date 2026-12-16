using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Interop;

namespace MoliRec;

public sealed class HotkeyManager : IDisposable
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    public const int WM_HOTKEY = 0x0312;
    public const int ID_TOGGLE = 1, ID_PAUSE = 2, ID_STOP = 3;

    private IntPtr _hwnd;
    private HwndSource? _source;
    private Action<int>? _callback;

    public bool ToggleOk { get; private set; }
    public bool PauseOk { get; private set; }
    public bool StopOk { get; private set; }

    public static bool TryParse(string text, out uint mods, out uint vk)
    {
        mods = 0; vk = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var parts = text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) return false;
        string keyPart = parts[^1];
        for (int i = 0; i < parts.Length - 1; i++)
        {
            switch (parts[i].ToLowerInvariant())
            {
                case "ctrl": case "control": mods |= 0x2; break;
                case "alt": mods |= 0x1; break;
                case "shift": mods |= 0x4; break;
                case "win": case "windows": mods |= 0x8; break;
                default: return false;
            }
        }
        if (!Enum.TryParse<Key>(keyPart, true, out var key) || key == Key.None) return false;
        var v = KeyInterop.VirtualKeyFromKey(key);
        if (v == 0) return false;
        vk = (uint)v;
        return true;
    }

    public void Attach(IntPtr hwnd, Action<int> callback)
    {
        _hwnd = hwnd;
        _callback = callback;
        _source = HwndSource.FromHwnd(hwnd);
        _source?.AddHook(WndProc);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY)
        {
            _callback?.Invoke(wParam.ToInt32());
            handled = true;
        }
        return IntPtr.Zero;
    }

    public void UnregisterAll()
    {
        if (_hwnd == IntPtr.Zero) return;
        foreach (var id in new[] { ID_TOGGLE, ID_PAUSE, ID_STOP })
        {
            try { UnregisterHotKey(_hwnd, id); } catch { }
        }
        ToggleOk = PauseOk = StopOk = false;
    }

    public void RegisterAll(string toggle, string pause, string stop)
    {
        UnregisterAll();
        if (_hwnd == IntPtr.Zero) return;
        const uint noRepeat = 0x4000;
        ToggleOk = TryParse(toggle, out var m, out var v) && RegisterHotKey(_hwnd, ID_TOGGLE, m | noRepeat, v);
        PauseOk = TryParse(pause, out m, out v) && RegisterHotKey(_hwnd, ID_PAUSE, m | noRepeat, v);
        StopOk = TryParse(stop, out m, out v) && RegisterHotKey(_hwnd, ID_STOP, m | noRepeat, v);
    }

    public void Dispose()
    {
        UnregisterAll();
        try { _source?.RemoveHook(WndProc); } catch { }
    }
}

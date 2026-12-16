using System.Drawing;
using System.Windows.Forms;

namespace MoliRec;

/// <summary>系统托盘图标与菜单（C2）。</summary>
public sealed class TrayService : IDisposable
{
    private readonly NotifyIcon _icon;
    private readonly ContextMenuStrip _menu;
    private readonly Action _showMain, _toggle, _pause, _stop, _shotFull, _shotRegion, _openFolder, _exit, _toggleCamera, _toggleMagnifier;
    private bool _recording, _paused;

    public TrayService(Action showMain, Action toggle, Action pause, Action stop, Action shotFull, Action shotRegion,
        Action openFolder, Action exit, Action toggleCamera, Action toggleMagnifier)
    {
        _showMain = showMain; _toggle = toggle; _pause = pause; _stop = stop;
        _shotFull = shotFull; _shotRegion = shotRegion; _openFolder = openFolder; _exit = exit;
        _toggleCamera = toggleCamera; _toggleMagnifier = toggleMagnifier;

        _menu = new ContextMenuStrip();
        Icon? ico = null;
        try { ico = Icon.ExtractAssociatedIcon(Environment.ProcessPath!); } catch { }
        _icon = new NotifyIcon
        {
            Icon = ico ?? SystemIcons.Application,
            Visible = true,
            Text = Loc.S("茉莉录屏", "MoliRec"),
        };
        _icon.DoubleClick += (_, _) => _showMain();
        _icon.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) _showMain(); };
        Rebuild();
    }

    public void SetState(bool recording, bool paused)
    {
        _recording = recording; _paused = paused;
        Rebuild();
    }

    public void Rebuild()
    {
        try
        {
            _menu.Items.Clear();
            _menu.Items.Add(new ToolStripMenuItem(Loc.S(_recording ? "停止录制" : "开始录制", _recording ? "Stop recording" : "Start recording"), null, (_, _) => _toggle()));
            if (_recording)
            {
                _menu.Items.Add(new ToolStripMenuItem(Loc.S(_paused ? "继续录制" : "暂停录制", _paused ? "Resume" : "Pause"), null, (_, _) => _pause()));
                _menu.Items.Add(new ToolStripMenuItem(Loc.S("结束并保存", "Stop and save"), null, (_, _) => _stop()));
            }
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(new ToolStripMenuItem(Loc.S("全屏截图", "Screenshot: full screen"), null, (_, _) => _shotFull()));
            _menu.Items.Add(new ToolStripMenuItem(Loc.S("区域截图", "Screenshot: region"), null, (_, _) => _shotRegion()));
            _menu.Items.Add(new ToolStripMenuItem(Loc.S("摄像头画中画 开/关", "Camera overlay on/off"), null, (_, _) => _toggleCamera()));
            _menu.Items.Add(new ToolStripMenuItem(Loc.S("放大镜 开/关", "Magnifier on/off"), null, (_, _) => _toggleMagnifier()));
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(new ToolStripMenuItem(Loc.S("打开保存文件夹", "Open recordings folder"), null, (_, _) => _openFolder()));
            _menu.Items.Add(new ToolStripMenuItem(Loc.S("显示主窗口", "Show window"), null, (_, _) => _showMain()));
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(new ToolStripMenuItem(Loc.S("退出", "Exit"), null, (_, _) => _exit()));
            _icon.ContextMenuStrip = _menu;
            _icon.Text = _recording
                ? Loc.S(_paused ? "茉莉录屏 · 已暂停" : "茉莉录屏 · 录制中", _paused ? "MoliRec · Paused" : "MoliRec · Recording")
                : Loc.S("茉莉录屏", "MoliRec");
        }
        catch { }
    }

    public void ShowBalloon(string title, string text)
    {
        try
        {
            _icon.BalloonTipTitle = title;
            _icon.BalloonTipText = text;
            _icon.ShowBalloonTip(2500);
        }
        catch { }
    }

    public void Dispose()
    {
        try { _icon.Visible = false; _icon.Dispose(); } catch { }
        try { _menu.Dispose(); } catch { }
    }
}

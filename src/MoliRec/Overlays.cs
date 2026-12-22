using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;

namespace MoliRec;

// ============================================================
// 区域框选（C6 + A3）：覆盖单个显示器的半透明遮罩，拖拽选区
// ============================================================
public sealed class RegionSelectorWindow : Window
{
    private readonly MonitorInfo _monitor;
    private readonly string _hint;
    private Point? _start;
    private Point _cur;
    private bool _dragging;
    private bool _finished;
    public IntRect? Result { get; private set; }

    private RegionSelectorWindow(MonitorInfo monitor, string hint)
    {
        _monitor = monitor;
        _hint = hint;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Cursor = Cursors.Cross;
        Focusable = true;
        ShowActivated = true;
    }

    public static Task<IntRect?> SelectAsync(MonitorInfo monitor, string hint)
    {
        var tcs = new TaskCompletionSource<IntRect?>();
        var w = new RegionSelectorWindow(monitor, hint);
        w.SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(w).Handle;
            Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, monitor.Bounds.X, monitor.Bounds.Y, monitor.Bounds.W, monitor.Bounds.H, Native.SWP_SHOWWINDOW);
        };
        w.Loaded += (_, _) =>
        {
            w.Activate();
            w.Focus();
            Keyboard.Focus(w);
        };
        w.Closed += (_, _) => tcs.TrySetResult(w.Result);
        w.Show();
        return tcs.Task;
    }

    private Rect DipRect(Point a, Point b)
    {
        double x = Math.Min(a.X, b.X), y = Math.Min(a.Y, b.Y);
        double w = Math.Abs(a.X - b.X), h = Math.Abs(a.Y - b.Y);
        return new Rect(x, y, w, h);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        _start = e.GetPosition(this);
        _cur = _start.Value;
        _dragging = true;
        CaptureMouse();
        InvalidateVisual();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_dragging)
        {
            _cur = e.GetPosition(this);
            InvalidateVisual();
        }
        else
        {
            _cur = e.GetPosition(this);
            InvalidateVisual();
        }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (!_dragging || _start == null) return;
        _dragging = false;
        ReleaseMouseCapture();
        var rect = DipRect(_start.Value, e.GetPosition(this));
        var dpi = VisualTreeHelper.GetDpi(this);
        int px = _monitor.Bounds.X + (int)Math.Round(rect.X * dpi.DpiScaleX);
        int py = _monitor.Bounds.Y + (int)Math.Round(rect.Y * dpi.DpiScaleY);
        int pw = (int)Math.Round(rect.Width * dpi.DpiScaleX);
        int ph = (int)Math.Round(rect.Height * dpi.DpiScaleY);
        if (pw < 24 || ph < 24)
        {
            InvalidateVisual();
            return;
        }
        Result = new IntRect(px, py, pw, ph);
        _finished = true;
        Close();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key == Key.Escape)
        {
            Result = null;
            Close();
        }
        else if (e.Key == Key.Enter && _finished) Close();
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        double w = ActualWidth, h = ActualHeight;
        if (w <= 0 || h <= 0) return;
        var dpi = VisualTreeHelper.GetDpi(this);

        Rect? sel = null;
        if (_start != null && (_dragging || _finished)) sel = DipRect(_start.Value, _cur);
        else if (!_dragging && _start == null && _cur != default && false) sel = null;

        var full = new RectangleGeometry(new Rect(0, 0, w, h));
        Geometry dimGeo = full;
        if (sel is { Width: > 0, Height: > 0 } r)
        {
            dimGeo = Geometry.Combine(full, new RectangleGeometry(r), GeometryCombineMode.Exclude, null);
        }
        dc.DrawGeometry(new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x99, 0x0B, 0x10, 0x12)), null, dimGeo);

        if (sel is { Width: > 0, Height: > 0 } sr)
        {
            var accent = ThemeService.AccentColor;
            var pen = new Pen(new SolidColorBrush(accent), 2);
            dc.DrawRectangle(null, pen, sr);
            // 四角小方块
            double s = 6;
            var fb = new SolidColorBrush(accent);
            dc.DrawRectangle(fb, null, new Rect(sr.Left - s / 2, sr.Top - s / 2, s, s));
            dc.DrawRectangle(fb, null, new Rect(sr.Right - s / 2, sr.Top - s / 2, s, s));
            dc.DrawRectangle(fb, null, new Rect(sr.Left - s / 2, sr.Bottom - s / 2, s, s));
            dc.DrawRectangle(fb, null, new Rect(sr.Right - s / 2, sr.Bottom - s / 2, s, s));

            // 尺寸提示
            int pw = (int)Math.Round(sr.Width * dpi.DpiScaleX);
            int ph = (int)Math.Round(sr.Height * dpi.DpiScaleY);
            var txt = new FormattedText($"{pw} × {ph}", CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                new Typeface(new FontFamily("Segoe UI, Microsoft YaHei UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal),
                12, Brushes.White, dpi.PixelsPerDip);
            double tw = txt.Width + 14, th = txt.Height + 8;
            double tx = sr.Left, ty = sr.Top - th - 6;
            if (ty < 8) ty = sr.Top + 8;
            if (tx + tw > w - 4) tx = w - tw - 4;
            dc.DrawRoundedRectangle(new SolidColorBrush(System.Windows.Media.Color.FromArgb(0xE0, 0x14, 0x1A, 0x1B)), null, new Rect(tx, ty, tw, th), 6, 6);
            dc.DrawText(txt, new Point(tx + 7, ty + 4));
        }

        // 顶部提示条
        if (!string.IsNullOrEmpty(_hint))
        {
            var hintText = new FormattedText(_hint, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                new Typeface(new FontFamily("Microsoft YaHei UI, Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal),
                14, Brushes.White, dpi.PixelsPerDip);
            double hw = hintText.Width + 32, hh = hintText.Height + 16;
            double hx = (w - hw) / 2, hy = 28;
            dc.DrawRoundedRectangle(new SolidColorBrush(System.Windows.Media.Color.FromArgb(0xE6, 0x12, 0x17, 0x18)), null, new Rect(hx, hy, hw, hh), 12, 12);
            dc.DrawText(hintText, new Point(hx + 16, hy + 8));
        }
    }
}

// ============================================================
// 倒计时（C4）：置顶、不激活、不录入画面
// ============================================================
public sealed class CountdownWindow : Window
{
    private readonly TextBlock _text;
    private readonly Border _card;

    private CountdownWindow(MonitorInfo monitor)
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        IsHitTestVisible = false;
        Width = 180;
        Height = 180;
        WindowStartupLocation = WindowStartupLocation.Manual;

        _card = new Border
        {
            CornerRadius = new CornerRadius(28),
            Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0xE6, 0x12, 0x17, 0x18)),
            Child = _text = new TextBlock
            {
                Text = "3",
                Foreground = Brushes.White,
                FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI"),
                FontWeight = FontWeights.Bold,
                FontSize = 86,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        Content = _card;
        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            int x = monitor.Bounds.X + monitor.Bounds.W / 2 - 90;
            int y = monitor.Bounds.Y + 110;
            Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, x, y, 180, 180, Native.SWP_SHOWWINDOW | Native.SWP_NOACTIVATE);
            try { if (Environment.GetEnvironmentVariable("MOLIREC_CAPTURE_OVERLAYS") != "1") Native.SetWindowDisplayAffinity(hwnd, Native.WDA_EXCLUDEFROMCAPTURE); } catch { }
        };
    }

    public static async Task RunAsync(MonitorInfo monitor, int seconds, CancellationToken ct = default)
    {
        if (seconds <= 0) return;
        var w = new CountdownWindow(monitor);
        w.Show();
        try
        {
            for (int i = seconds; i >= 1; i--)
            {
                ct.ThrowIfCancellationRequested();
                w._text.Text = i.ToString();
                await Task.Delay(1000, ct);
            }
        }
        finally
        {
            try { w.Close(); } catch { }
        }
    }
}

// ============================================================
// 录制悬浮条（C5）：计时、双路电平、静音、暂停、结束；不录入画面
// ============================================================
public sealed class FloatingBarWindow : Window
{
    public event Action? PauseClicked;
    public event Action? StopClicked;
    public event Action? MuteClicked;

    private readonly TextBlock _timer;
    private readonly TextBlock _noticeText;
    private readonly TextBlock _sysLabel, _micLabel, _muteText, _pauseText, _stopText;
    private readonly Border _sysFill, _micFill, _mutePill, _pausePill, _stopPill, _dot;
    private readonly Border _root;
    private const double MeterMax = 56;
    private const double BarWidth = 436;

    public FloatingBarWindow()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;

        _dot = new Border { Width = 10, Height = 10, CornerRadius = new CornerRadius(5), Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE5, 0x48, 0x4D)), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
        _timer = new TextBlock { Text = "00:00", Foreground = Brushes.White, FontFamily = new FontFamily("Consolas, Segoe UI"), FontWeight = FontWeights.SemiBold, FontSize = 17, VerticalAlignment = VerticalAlignment.Center, MinWidth = 58, Margin = new Thickness(0, 0, 8, 0) };
        _noticeText = new TextBlock
        {
            Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF2, 0xB1, 0x3C)),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0),
            Visibility = Visibility.Collapsed,
        };

        // 双电平（B4）
        Border MakeMeter(out Border fill, out TextBlock label, string text)
        {
            label = new TextBlock { Text = text, Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xB8, 0xC2, 0xBF)), FontSize = 10, Margin = new Thickness(0, 0, 0, 2) };
            var track = new Border { Width = MeterMax, Height = 4, CornerRadius = new CornerRadius(2), Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x3A, 0x44, 0x43)), HorizontalAlignment = HorizontalAlignment.Left };
            fill = new Border { Width = 0, Height = 4, CornerRadius = new CornerRadius(2), Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x4C, 0xC3, 0x8A)), HorizontalAlignment = HorizontalAlignment.Left };
            var g = new Grid { Width = MeterMax, Height = 4 };
            g.Children.Add(track);
            g.Children.Add(fill);
            var sp = new StackPanel { Orientation = Orientation.Vertical, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
            sp.Children.Add(label);
            sp.Children.Add(g);
            return new Border { Child = sp, Width = MeterMax, Height = 30 };
        }
        var sysMeter = MakeMeter(out _sysFill, out _sysLabel, Loc.S("系统声", "System"));
        var micMeter = MakeMeter(out _micFill, out _micLabel, Loc.S("麦克风", "Mic"));

        Border MakePill(out TextBlock label, string text, Microsoft.Win32.SafeHandles.SafeWaitHandle? _ = null)
        {
            label = new TextBlock { Text = text, Foreground = Brushes.White, FontSize = 12, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
            var b = new Border
            {
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(10, 7, 10, 7),
                Margin = new Thickness(6, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x33, 0x3D, 0x3C)),
                Cursor = Cursors.Hand,
                Child = label,
            };
            // 阻止点击按钮时冒泡到 _root 触发 DragMove()；否则按钮的 MouseLeftButtonUp 永远收不到（悬浮条上的按钮点不动）
            b.MouseLeftButtonDown += (_, e) => { e.Handled = true; };
            return b;
        }

        _mutePill = MakePill(out _muteText, Loc.S("麦克风", "Mic"));
        _pausePill = MakePill(out _pauseText, Loc.S("暂停", "Pause"));
        _pausePill.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x3E, 0x4A, 0x48));
        _stopPill = MakePill(out _stopText, Loc.S("结束", "Stop"));
        _stopPill.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xD9, 0x45, 0x3B));

        _mutePill.MouseLeftButtonUp += (_, e) => { e.Handled = true; MuteClicked?.Invoke(); };
        _pausePill.MouseLeftButtonUp += (_, e) => { e.Handled = true; PauseClicked?.Invoke(); };
        _stopPill.MouseLeftButtonUp += (_, e) => { e.Handled = true; StopClicked?.Invoke(); };

        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(_dot);
        row.Children.Add(_timer);
        row.Children.Add(_noticeText);
        row.Children.Add(sysMeter);
        row.Children.Add(micMeter);
        row.Children.Add(_mutePill);
        row.Children.Add(_pausePill);
        row.Children.Add(_stopPill);

        _root = new Border
        {
            CornerRadius = new CornerRadius(16),
            Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0xF0, 0x17, 0x1D, 0x1E)),
            Padding = new Thickness(14, 10, 12, 10),
            Child = row,
            Cursor = Cursors.SizeAll,
        };
        Content = _root;

        _root.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState == MouseButtonState.Pressed)
            {
                try { DragMove(); } catch { }
            }
        };
        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            // 仅用于宣传片/演示录制：设置 MOLIREC_CAPTURE_OVERLAYS=1 时允许把悬浮条录进画面；正常使用仍不进入画面
            try { if (Environment.GetEnvironmentVariable("MOLIREC_CAPTURE_OVERLAYS") != "1") Native.SetWindowDisplayAffinity(hwnd, Native.WDA_EXCLUDEFROMCAPTURE); } catch { }
            var wa = System.Windows.Forms.Screen.PrimaryScreen?.WorkingArea ?? new System.Drawing.Rectangle(0, 0, 1920, 1080);
            // 创建后按实际尺寸居中到主屏顶部
            Dispatcher.BeginInvoke(new Action(() =>
            {
                int wpx = (int)Math.Round(ActualWidth * VisualTreeHelper.GetDpi(this).DpiScaleX);
                int x = wa.Left + (wa.Width - wpx) / 2;
                int y = wa.Top + 18;
                Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, x, y, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
            }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        };
    }

    public void ApplyLanguage()
    {
        _sysLabel.Text = Loc.S("系统声", "System");
        _micLabel.Text = Loc.S("麦克风", "Mic");
        _stopText.Text = Loc.S("结束", "Stop");
    }

    public void SetTime(TimeSpan t)
    {
        _timer.Text = t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes:00}:{t.Seconds:00}";
    }

    public void SetLevels(float sys, float mic)
    {
        _sysFill.Width = Math.Clamp(Math.Sqrt(sys) * MeterMax, 0, MeterMax);
        _micFill.Width = Math.Clamp(Math.Sqrt(mic) * MeterMax, 0, MeterMax);
    }

    public void SetPaused(bool paused)
    {
        _pauseText.Text = paused ? Loc.S("继续", "Resume") : Loc.S("暂停", "Pause");
        _dot.Background = new SolidColorBrush(paused ? System.Windows.Media.Color.FromRgb(0xF2, 0xB1, 0x3C) : System.Windows.Media.Color.FromRgb(0xE5, 0x48, 0x4D));
    }

    public void SetMuted(bool muted)
    {
        _muteText.Text = muted ? Loc.S("已静音", "Muted") : Loc.S("麦克风", "Mic");
        _mutePill.Background = new SolidColorBrush(muted ? System.Windows.Media.Color.FromRgb(0xB9, 0x4A, 0x3C) : System.Windows.Media.Color.FromRgb(0x33, 0x3D, 0x3C));
    }

    /// <summary>悬浮条上的临时状态文字（例如采集断流已自动暂停）；传 null/空隐藏。</summary>
    public void SetNotice(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            _noticeText.Visibility = Visibility.Collapsed;
        }
        else
        {
            if (_noticeText.Text != text) _noticeText.Text = text;
            _noticeText.Visibility = Visibility.Visible;
        }
    }
}

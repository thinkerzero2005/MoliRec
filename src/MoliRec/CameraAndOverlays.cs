using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Windows.Devices.Enumeration;
using Windows.Graphics.Imaging;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.MediaProperties;

namespace MoliRec;

// ============================================================
// 窗口选择器（A2）
// ============================================================
public sealed class WindowPickerWindow : Window
{
    private readonly ListBox _list;
    public WindowCandidate? Selected { get; private set; }

    public WindowPickerWindow(string? preselectTitle)
    {
        Title = Loc.S("选择要录制的窗口", "Choose a window to record");
        Width = 560;
        Height = 460;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        ResizeMode = ResizeMode.CanResizeWithGrip;
        Background = (System.Windows.Media.Brush)System.Windows.Application.Current.Resources["BgBrush"];
        Foreground = (System.Windows.Media.Brush)System.Windows.Application.Current.Resources["TextBrush"];
        FontFamily = new System.Windows.Media.FontFamily("Microsoft YaHei UI, Segoe UI");

        var root = new Grid { Margin = new Thickness(16) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var top = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        var refresh = new Button { Content = Loc.S("刷新列表", "Refresh"), Padding = new Thickness(10, 5, 10, 5) };
        refresh.Click += (_, _) => Reload(preselectTitle);
        DockPanel.SetDock(refresh, Dock.Right);
        top.Children.Add(refresh);
        top.Children.Add(new TextBlock { Text = Loc.S("选中一个窗口，然后点“确定”。被遮挡的窗口也可以完整录制。", "Pick a window and click OK. Occluded windows are captured correctly."), VerticalAlignment = VerticalAlignment.Center, Foreground = (System.Windows.Media.Brush)System.Windows.Application.Current.Resources["SubTextBrush"] });
        Grid.SetRow(top, 0);
        root.Children.Add(top);

        _list = new ListBox
        {
            DisplayMemberPath = "Title",
            Background = (System.Windows.Media.Brush)System.Windows.Application.Current.Resources["CardBrush"],
            Foreground = (System.Windows.Media.Brush)System.Windows.Application.Current.Resources["TextBrush"],
            BorderBrush = (System.Windows.Media.Brush)System.Windows.Application.Current.Resources["BorderBrush"],
            FontSize = 13,
        };
        _list.MouseDoubleClick += (_, _) => Accept();
        Grid.SetRow(_list, 1);
        root.Children.Add(_list);

        var bottom = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        var cancel = new Button { Content = Loc.S("取消", "Cancel"), Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(16, 7, 16, 7) };
        cancel.Click += (_, _) => { DialogResult = false; Close(); };
        var ok = new Button { Content = Loc.S("确定", "OK"), Padding = new Thickness(20, 7, 20, 7) };
        ok.Style = (Style)System.Windows.Application.Current.Resources["PrimaryButton"];
        ok.Click += (_, _) => Accept();
        bottom.Children.Add(cancel);
        bottom.Children.Add(ok);
        Grid.SetRow(bottom, 2);
        root.Children.Add(bottom);

        Content = root;
        Reload(preselectTitle);
    }

    private void Reload(string? preselectTitle)
    {
        var items = Native.GetTopWindows()
            .OrderByDescending(w => !string.IsNullOrEmpty(w.Title))
            .ToList();
        _list.ItemsSource = items;
        _list.DisplayMemberPath = "Title";
        if (!string.IsNullOrEmpty(preselectTitle))
        {
            var hit = items.FirstOrDefault(w => w.Title.Contains(preselectTitle, StringComparison.OrdinalIgnoreCase));
            if (hit != null) _list.SelectedItem = hit;
        }
        if (_list.SelectedItem == null && items.Count > 0) _list.SelectedIndex = 0;
    }

    private void Accept()
    {
        if (_list.SelectedItem is WindowCandidate c)
        {
            Selected = c;
            DialogResult = true;
            Close();
        }
    }
}

// ============================================================
// 摄像头画中画（E1）：圆形 / 圆角矩形悬浮窗，随屏幕一起被录入
// ============================================================
public sealed class CameraOverlayWindow : Window
{
    [ComImport, Guid("5B0D3235-4DBA-4D44-865E-8F1D0E4FD04D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMemoryBufferByteAccess
    {
        [PreserveSig] int GetBuffer(out IntPtr buffer, out uint capacity);
    }

    private MediaCapture? _capture;
    private MediaFrameReader? _reader;
    private Border _frame = null!;
    private ImageBrush _brush = null!;
    private WriteableBitmap? _bitmap;
    private byte[]? _pixels;
    private int _pixW, _pixH;
    private long _lastUiTick;
    private volatile bool _busy;
    public event Action<string>? Failed;

    private CameraOverlayWindow(bool circle)
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = System.Windows.Media.Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        Width = 220;
        Height = 220;
        WindowStartupLocation = WindowStartupLocation.Manual;
        ToolTip = Loc.S("按住拖动位置；关闭请在主窗口或托盘里切换“摄像头”", "Drag to move. Turn it off from the main window or tray.");

        _brush = new ImageBrush { Stretch = Stretch.UniformToFill };
        _frame = new Border
        {
            CornerRadius = new CornerRadius(circle ? 110 : 22),
            Background = _brush,
            BorderBrush = System.Windows.Media.Brushes.White,
            BorderThickness = new Thickness(2.5),
            Cursor = Cursors.SizeAll,
        };
        Content = _frame;
        _frame.MouseLeftButtonDown += (_, e) => { if (e.ButtonState == MouseButtonState.Pressed) { try { DragMove(); } catch { } } };
        _frame.MouseRightButtonUp += (_, _) => { try { Close(); } catch { } };
        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            var wa = System.Windows.Forms.Screen.PrimaryScreen?.WorkingArea ?? new System.Drawing.Rectangle(0, 0, 1920, 1080);
            // WorkingArea 是物理像素，而窗口尺寸 Width/Height 是 DIP，高 DPI 下必须按比例换算，否则会被推到屏幕外
            double s = Native.GetDpiForWindow(hwnd) / 96.0;
            int wpx = (int)Math.Round(Width * s), hpx = (int)Math.Round(Height * s), margin = (int)Math.Round(28 * s);
            int x = wa.Right - wpx - margin, y = wa.Bottom - hpx - margin;
            Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, x, y, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
        };
        Closed += (_, _) => _ = StopAsync();
    }

    public static async Task<CameraOverlayWindow> CreateAsync(bool circle, NativeWindowHandleOwner? _ = null)
    {
        var w = new CameraOverlayWindow(circle);
        await w.InitAsync();
        return w;
    }

    private async Task InitAsync()
    {
        var devices = await DeviceInformation.FindAllAsync(DeviceClass.VideoCapture);
        if (devices.Count == 0)
            throw new InvalidOperationException(Loc.S("未检测到摄像头。", "No camera was detected."));
        var settings = new MediaCaptureInitializationSettings
        {
            VideoDeviceId = devices[0].Id,
            StreamingCaptureMode = StreamingCaptureMode.Video,
            MemoryPreference = MediaCaptureMemoryPreference.Cpu,
            SharingMode = MediaCaptureSharingMode.ExclusiveControl,
        };
        _capture = new MediaCapture();
        await _capture.InitializeAsync(settings);
        MediaFrameSource? source = null;
        foreach (var s in _capture.FrameSources.Values)
        {
            if (s.Info.SourceKind == MediaFrameSourceKind.Color) { source = s; break; }
        }
        if (source == null) throw new InvalidOperationException("No color frame source");
        _reader = await _capture.CreateFrameReaderAsync(source, MediaEncodingSubtypes.Bgra8);
        _reader.FrameArrived += OnFrameArrived;
        var status = await _reader.StartAsync();
        if (status != MediaFrameReaderStartStatus.Success)
            throw new InvalidOperationException("Camera start failed: " + status);
    }

    private void OnFrameArrived(MediaFrameReader sender, MediaFrameArrivedEventArgs args)
    {
        if (_busy) return;
        _busy = true;
        try
        {
            using var frame = sender.TryAcquireLatestFrame();
            var sb = frame?.VideoMediaFrame?.SoftwareBitmap;
            if (sb == null) return;
            SoftwareBitmap? converted = null;
            try
            {
                converted = (sb.BitmapPixelFormat == BitmapPixelFormat.Bgra8 && sb.BitmapAlphaMode == BitmapAlphaMode.Premultiplied)
                    ? SoftwareBitmap.Copy(sb)
                    : SoftwareBitmap.Convert(sb, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
                int w = converted.PixelWidth, h = converted.PixelHeight;
                using var buffer = converted.LockBuffer(BitmapBufferAccessMode.Read);
                var plane = buffer.GetPlaneDescription(0);
                int len = plane.Stride * plane.Height;
                if (_pixels == null || _pixels.Length < len || _pixW != w || _pixH != h)
                {
                    _pixels = new byte[len];
                    _pixW = w; _pixH = h;
                }
                using var reference = buffer.CreateReference();
                var access = WinRT.CastExtensions.As<IMemoryBufferByteAccess>(reference);
                access.GetBuffer(out var ptr, out var cap);
                Marshal.Copy(ptr, _pixels, 0, Math.Min(len, (int)cap));

                long now = Environment.TickCount64;
                if (now - _lastUiTick < 33) return;
                _lastUiTick = now;
                int stride = plane.Stride;
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    try
                    {
                        if (_bitmap == null || _bitmap.PixelWidth != w || _bitmap.PixelHeight != h)
                        {
                            _bitmap = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgra32, null);
                            _brush.ImageSource = _bitmap;
                        }
                        _bitmap.WritePixels(new Int32Rect(0, 0, w, h), _pixels!, stride, 0);
                    }
                    catch { }
                }), DispatcherPriority.Render);
            }
            finally { converted?.Dispose(); }
        }
        catch { }
        finally { _busy = false; }
    }

    private async Task StopAsync()
    {
        try
        {
            if (_reader != null)
            {
                _reader.FrameArrived -= OnFrameArrived;
                await _reader.StopAsync();
                _reader.Dispose();
                _reader = null;
            }
        }
        catch { }
        try { _capture?.Dispose(); } catch { }
        _capture = null;
    }

    public sealed class NativeWindowHandleOwner { }
}

// ============================================================
// 放大镜（E4）：跟随光标，放大光标附近区域
// ============================================================
public sealed class MagnifierWindow : Window
{
    private readonly System.Windows.Controls.Image _image;
    private readonly DispatcherTimer _timer;
    private readonly double _zoom;
    private readonly int _wpx, _hpx;
    private IntPtr _hwnd;
    private bool _tickBusy;

    public MagnifierWindow(double zoom = 2.0)
    {
        _zoom = Math.Clamp(zoom, 1.2, 4.0);
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = System.Windows.Media.Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        IsHitTestVisible = false;
        Width = 288;
        Height = 196;
        WindowStartupLocation = WindowStartupLocation.Manual;

        _image = new System.Windows.Controls.Image { Stretch = Stretch.Fill };
        var border = new Border
        {
            CornerRadius = new CornerRadius(12),
            BorderBrush = new SolidColorBrush(ThemeService.AccentColor),
            BorderThickness = new Thickness(2),
            Background = System.Windows.Media.Brushes.Black,
            Child = _image,
        };
        Content = border;

        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            Native.MakeClickThrough(_hwnd);
            var dpi = Native.GetDpiForWindow(_hwnd);
            double scale = dpi / 96.0;
            _wpxNum = (int)Math.Round(288 * scale);
            _hpxNum = (int)Math.Round(196 * scale);
        };
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        _timer.Tick += (_, _) => Tick();
        Loaded += (_, _) => { _timer.Start(); Tick(); };
        Closed += (_, _) => _timer.Stop();
    }

    private int _wpxNum = 288, _hpxNum = 196;

    private void Tick()
    {
        if (_tickBusy || _hwnd == IntPtr.Zero) return;
        _tickBusy = true;
        try
        {
            Native.GetCursorPos(out var pt);
            int cx = pt.X, cy = pt.Y;
            int winW = Math.Max(64, _wpxNum), winH = Math.Max(64, _hpxNum);
            int srcW = Math.Max(16, (int)(winW / _zoom));
            int srcH = Math.Max(16, (int)(winH / _zoom));
            int sx = cx - srcW / 2, sy = cy - srcH / 2;

            using var src = new Bitmap(srcW, srcH, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(src))
            {
                g.CopyFromScreen(sx, sy, 0, 0, new System.Drawing.Size(srcW, srcH), CopyPixelOperation.SourceCopy);
            }
            using var dst = new Bitmap(winW, winH, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(dst))
            {
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBilinear;
                g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                g.DrawImage(src, new System.Drawing.Rectangle(0, 0, winW, winH));
                // 中心十字
                using var pen = new System.Drawing.Pen(System.Drawing.Color.FromArgb(160, 255, 255, 255), Math.Max(1f, winW / 144f));
                g.DrawLine(pen, winW / 2 - 10, winH / 2, winW / 2 + 10, winH / 2);
                g.DrawLine(pen, winW / 2, winH / 2 - 10, winW / 2, winH / 2 + 10);
            }
            var data = dst.LockBits(new System.Drawing.Rectangle(0, 0, winW, winH), ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            try
            {
                var bmp = BitmapSource.Create(winW, winH, 96, 96, PixelFormats.Bgra32, null, data.Scan0, data.Stride * winH, data.Stride);
                bmp.Freeze();
                _image.Source = bmp;
            }
            finally { dst.UnlockBits(data); }

            // 位置：光标右下方，越界则收回
            var wa = System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point(cx, cy)).WorkingArea;
            int wx = cx + 26, wy = cy + 26;
            if (wx + winW > wa.Right) wx = cx - winW - 26;
            if (wy + winH > wa.Bottom) wy = cy - winH - 26;
            if (wx < wa.Left) wx = wa.Left;
            if (wy < wa.Top) wy = wa.Top;
            Native.SetWindowPos(_hwnd, Native.HWND_TOPMOST, wx, wy, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
        }
        catch { }
        finally { _tickBusy = false; }
    }
}

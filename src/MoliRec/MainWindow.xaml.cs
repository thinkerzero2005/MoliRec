using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace MoliRec;

public partial class MainWindow : Window
{
    private AppSettings S => SettingsService.Current;
    private HotkeyManager? _hotkeys;
    private IntPtr _hwnd;
    private RecordingSession? _session;
    private FloatingBarWindow? _bar;
    private readonly DispatcherTimer _uiTimer = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private ScopeMode _mode = ScopeMode.Full;
    private bool _loading;
    private bool _busyStarting;
    private bool _countingDown;
    private CancellationTokenSource? _countdownCts;
    private volatile bool _stopping;
    private TaskCompletionSource? _saveDone;
    private bool _exiting;
    private string? _lastSaved;
    private string? _lastMixed;
    private CameraOverlayWindow? _camera;
    private MagnifierWindow? _magnifier;
    private bool _trayHintShown;

    public TrayService? Tray { get; set; }
    public Action? ExitRequested { get; set; }

    public MainWindow()
    {
        InitializeComponent();
        _loading = true;
        chkSystem.IsChecked = S.SystemAudioEnabled;
        chkMic.IsChecked = S.MicrophoneEnabled;
        chkMix.IsChecked = S.MixAudioFile;
        chkCamera.IsChecked = false;
        chkMagnifier.IsChecked = false;
        _mode = S.LastMode switch { "window" => ScopeMode.Window, "region" => ScopeMode.Region, _ => ScopeMode.Full };
        _loading = false;

        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
        _uiTimer.Tick += (_, _) => UpdateRecordingUi();
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        Native.TryRoundCorners(_hwnd);
        _hotkeys = new HotkeyManager();
        _hotkeys.Attach(_hwnd, OnHotkey);
        RegisterHotkeys();
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        ApplyLanguage();
        ApplyCardStyles();
        UpdateScopeInfo();
        UpdateSummary();
        await Task.Delay(150);
        if (S.CameraEnabled && chkCamera.IsChecked == true) _ = OpenCameraAsync();
        if (S.MagnifierEnabled && chkMagnifier.IsChecked == true) OpenMagnifier();
    }

    private void RegisterHotkeys()
    {
        if (_hotkeys == null) return;
        _hotkeys.RegisterAll(S.HotkeyToggle, S.HotkeyPause, S.HotkeyStop);
        if (S.HotkeysEnabled && (!_hotkeys.ToggleOk || !_hotkeys.PauseOk || !_hotkeys.StopOk))
        {
            var failed = new List<string>();
            if (!_hotkeys.ToggleOk) failed.Add(S.HotkeyToggle);
            if (!_hotkeys.PauseOk) failed.Add(S.HotkeyPause);
            if (!_hotkeys.StopOk) failed.Add(S.HotkeyStop);
            if (failed.Count > 0)
                tbStatus.Text = Loc.S("部分热键被占用或无效：" + string.Join("、", failed) + "（可在设置中修改）", "Some hotkeys are unavailable: " + string.Join(", ", failed));
        }
    }

    private void OnHotkey(int id)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            switch (id)
            {
                case HotkeyManager.ID_TOGGLE:
                    if (_countingDown) { _countdownCts?.Cancel(); return; }
                    if (_session != null) { _ = StopRecordingAsync(); }
                    else if (!_busyStarting) { _ = StartFlowAsync(); }
                    break;
                case HotkeyManager.ID_PAUSE:
                    PauseResume();
                    break;
                case HotkeyManager.ID_STOP:
                    if (_session != null) { _ = StopRecordingAsync(); }
                    break;
            }
        }));
    }

    // ---------------- 语言 / 主题 / 设置刷新 ----------------
    public void ApplyLanguage()
    {
        Loc.Apply(this);
        miShotFull.Header = Loc.S("全屏截图", "Screenshot: full screen");
        miShotRegion.Header = Loc.S("区域截图", "Screenshot: region");
        chkSystem.Content = Loc.S("系统声音", "System audio");
        chkMic.Content = Loc.S("麦克风", "Microphone");
        chkMix.Content = Loc.S("额外输出混合音频", "Also export mixed audio");
        chkCamera.Content = Loc.S("摄像头画中画", "Camera overlay");
        chkMagnifier.Content = Loc.S("放大镜", "Magnifier");
        btnStart.Content = Loc.S("开始录制", "Start recording");
        btnPause.Content = Loc.S("暂停", "Pause");
        _bar?.ApplyLanguage();
        UpdateScopeInfo();
        UpdateSummary();
        UpdateHint();
        Tray?.Rebuild();
        if (_session != null) UpdateRecordingUi();
    }

    public void OnSettingsChanged()
    {
        _loading = true;
        chkSystem.IsChecked = S.SystemAudioEnabled;
        chkMic.IsChecked = S.MicrophoneEnabled;
        chkMix.IsChecked = S.MixAudioFile;
        _loading = false;
        ApplyCardStyles();
        ApplyLanguage();
        RegisterHotkeys();
        UpdateSummary();
    }

    public void OnThemeChanged()
    {
        ApplyCardStyles();
        if (_session == null) UpdateSelectionUiOnly();
    }

    private void ApplyCardStyles()
    {
        var accent = (Brush)Application.Current.Resources["AccentBrush"];
        var border = (Brush)Application.Current.Resources["BorderBrush"];
        var card = (Brush)Application.Current.Resources["CardBrush"];
        var soft = (Brush)Application.Current.Resources["SoftBrush"];
        foreach (var (b, m) in new[] { (cardFull, ScopeMode.Full), (cardWindow, ScopeMode.Window), (cardRegion, ScopeMode.Region) })
        {
            if (_mode == m) { b.BorderBrush = accent; b.BorderThickness = new Thickness(2); b.Background = soft; }
            else { b.BorderBrush = border; b.BorderThickness = new Thickness(1); b.Background = card; }
        }
    }

    private void UpdateSelectionUiOnly()
    {
        var accent = (Brush)Application.Current.Resources["AccentBrush"];
        var border = (Brush)Application.Current.Resources["BorderBrush"];
        var card = (Brush)Application.Current.Resources["CardBrush"];
        var soft = (Brush)Application.Current.Resources["SoftBrush"];
        foreach (var (b, m) in new[] { (cardFull, ScopeMode.Full), (cardWindow, ScopeMode.Window), (cardRegion, ScopeMode.Region) })
        {
            if (_mode == m) { b.BorderBrush = accent; b.BorderThickness = new Thickness(2); b.Background = soft; }
            else { b.BorderBrush = border; b.BorderThickness = new Thickness(1); b.Background = card; }
        }
    }

    private void UpdateScopeInfo()
    {
        var mons = Native.GetMonitors();
        int idx = Math.Clamp(S.LastMonitorIndex, 0, Math.Max(0, mons.Count - 1));
        var mon = mons.Count > 0 ? mons[idx] : null;
        tbMonitorInfo.Text = mon == null ? "" : Loc.S("显示器", "Display") + $" {idx + 1} · {mon.Bounds.W}×{mon.Bounds.H}" + (mon.IsPrimary ? Loc.S("（主屏）", " (primary)") : "");
        tbWindowInfo.Text = string.IsNullOrWhiteSpace(S.LastWindowTitle)
            ? Loc.S("点开始后选择窗口", "Pick a window on start")
            : S.LastWindowTitle!;
        tbRegionInfo.Text = S.LastRegionW > 0 && S.LastRegionH > 0
            ? Loc.S("上次区域", "Last area") + $" {S.LastRegionW}×{S.LastRegionH}"
            : Loc.S("点开始后拖拽框选", "Drag to select on start");
    }

    private void UpdateSummary()
    {
        var q = S.Quality switch
        {
            "standard" => Loc.S("标准画质", "Standard"),
            "ultra" => Loc.S("极高画质", "Ultra"),
            _ => Loc.S("高清画质", "High"),
        };
        tbSummary.Text = $"MP4 · {S.Fps} fps · {q} · " + Loc.S("倒计时", "Countdown") + $" {S.CountdownSeconds}s · " +
                         Loc.S("保存到 ", "Save to ") + S.SaveDirectory;
    }

    private void UpdateHint()
    {
        var warn = AppPaths.FfmpegPath == null
            ? Loc.S("⚠ 未找到 ffmpeg.exe（应位于程序目录 ffmpeg\\ffmpeg.exe），录制前请先补齐。 ", "⚠ ffmpeg.exe not found (expected at ffmpeg\\ffmpeg.exe). ")
            : "";
        if (_session != null) return;
        tbHint.Text = warn + Loc.S(
            $"热键：{S.HotkeyToggle} 开始/结束，{S.HotkeyPause} 暂停。录制时主窗口会隐藏，屏幕顶部出现悬浮控制条（不会被录进画面）；也可在系统托盘图标上右键操作。",
            $"Hotkeys: {S.HotkeyToggle} start/stop, {S.HotkeyPause} pause. The main window hides while recording and a floating bar appears at the top (not captured); tray icon offers the same actions.");
    }

    // ---------------- 选择范围 / 选项 ----------------
    private void Card_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_session != null || _countingDown || _busyStarting) return;
        if (sender is FrameworkElement fe && fe.Tag is string tag)
        {
            _mode = tag switch { "window" => ScopeMode.Window, "region" => ScopeMode.Region, _ => ScopeMode.Full };
            S.LastMode = tag;
            SettingsService.Save();
            ApplyCardStyles();
        }
    }

    private void Option_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        S.SystemAudioEnabled = chkSystem.IsChecked == true;
        S.MicrophoneEnabled = chkMic.IsChecked == true;
        S.MixAudioFile = chkMix.IsChecked == true;
        SettingsService.Save();
        UpdateSummary();
    }

    private void chkCamera_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        bool on = chkCamera.IsChecked == true;
        S.CameraEnabled = on;
        SettingsService.Save();
        if (on) _ = OpenCameraAsync();
        else CloseCamera();
    }

    private async Task OpenCameraAsync()
    {
        if (_camera != null) return;
        try
        {
            var w = await CameraOverlayWindow.CreateAsync(S.CameraCircle);
            w.Closed += (_, _) =>
            {
                if (ReferenceEquals(_camera, w))
                {
                    _camera = null;
                    _loading = true; chkCamera.IsChecked = false; _loading = false;
                    S.CameraEnabled = false; SettingsService.Save();
                }
            };
            _camera = w;
            w.Show();
        }
        catch (Exception ex)
        {
            _loading = true; chkCamera.IsChecked = false; _loading = false;
            S.CameraEnabled = false; SettingsService.Save();
            MessageBox.Show(this, Loc.S("摄像头不可用：", "Camera unavailable: ") + ex.Message, Loc.S("茉莉录屏", "MoliRec"), MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void CloseCamera()
    {
        var c = _camera;
        _camera = null;
        try { c?.Close(); } catch { }
    }

    private void chkMagnifier_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        bool on = chkMagnifier.IsChecked == true;
        S.MagnifierEnabled = on;
        SettingsService.Save();
        if (on) OpenMagnifier(); else CloseMagnifier();
    }

    private void OpenMagnifier()
    {
        if (_magnifier != null) return;
        _magnifier = new MagnifierWindow(2.0);
        _magnifier.Closed += (_, _) =>
        {
            _magnifier = null;
            _loading = true; chkMagnifier.IsChecked = false; _loading = false;
            S.MagnifierEnabled = false; SettingsService.Save();
        };
        _magnifier.Show();
    }

    private void CloseMagnifier()
    {
        var m = _magnifier;
        _magnifier = null;
        try { m?.Close(); } catch { }
    }

    // ---------------- 开始录制 ----------------
    private async void btnStart_Click(object sender, RoutedEventArgs e)
    {
        if (_countingDown) { _countdownCts?.Cancel(); return; }
        if (_session != null) { await StopRecordingAsync(); return; }
        await StartFlowAsync();
    }

    private async Task StartFlowAsync()
    {
        if (_busyStarting || _session != null) return;
        _busyStarting = true;
        try
        {
            if (AppPaths.FfmpegPath == null)
            {
                ShowMain();
                MessageBox.Show(this, Loc.S("未找到 ffmpeg.exe，请确认它位于程序目录的 ffmpeg\\ffmpeg.exe。", "ffmpeg.exe was not found. It should be at ffmpeg\\ffmpeg.exe next to MoliRec.exe."), Loc.S("茉莉录屏", "MoliRec"), MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            var s = S;
            var req = new RecordingRequest();
            MonitorInfo? mon = null;
            switch (_mode)
            {
                case ScopeMode.Full:
                    {
                        var mons = Native.GetMonitors();
                        int idx = Math.Clamp(s.LastMonitorIndex, 0, mons.Count - 1);
                        mon = mons[idx];
                        req.Mode = ScopeMode.Full;
                        req.Monitor = mon;
                        break;
                    }
                case ScopeMode.Window:
                    {
                        if (!IsVisible) ShowMain();
                        var picker = new WindowPickerWindow(s.LastWindowTitle) { Owner = this };
                        if (picker.ShowDialog() != true || picker.Selected == null) return;
                        req.Mode = ScopeMode.Window;
                        req.WindowHwnd = picker.Selected.Hwnd;
                        if (Native.IsIconic(req.WindowHwnd))
                        {
                            MessageBox.Show(this, Loc.S("该窗口处于最小化状态，请先还原窗口再录制。", "That window is minimized. Restore it first."), Loc.S("茉莉录屏", "MoliRec"), MessageBoxButton.OK, MessageBoxImage.Information);
                            return;
                        }
                        s.LastWindowTitle = picker.Selected.Title;
                        s.LastWindowProcess = picker.Selected.ProcessName;
                        SettingsService.Save();
                        UpdateScopeInfo();
                        break;
                    }
                case ScopeMode.Region:
                    {
                        Native.GetCursorPos(out var pt);
                        var selMon = Native.GetMonitorFromPoint(pt.X, pt.Y);
                        var hint = Loc.S("拖拽选择要录制的区域，松开即开始 · Esc 取消", "Drag to select the recording area · Esc to cancel");
                        var rect = await RegionSelectorWindow.SelectAsync(selMon, hint);
                        if (rect == null || !rect.Value.IsValid) return;
                        s.LastRegionX = rect.Value.X; s.LastRegionY = rect.Value.Y; s.LastRegionW = rect.Value.W; s.LastRegionH = rect.Value.H;
                        SettingsService.Save();
                        req.Mode = ScopeMode.Region;
                        req.Region = rect;
                        req.Monitor = Native.GetMonitorFromPoint(rect.Value.X + rect.Value.W / 2, rect.Value.Y + rect.Value.H / 2);
                        mon = req.Monitor;
                        UpdateScopeInfo();
                        break;
                    }
            }

            int countdown = s.CountdownSeconds;
            if (countdown > 0)
            {
                _countingDown = true;
                _countdownCts = new CancellationTokenSource();
                tbStatus.Text = Loc.S("倒计时中…按热键可取消", "Countdown… press the hotkey to cancel");
                try
                {
                    await CountdownWindow.RunAsync(req.Monitor ?? Native.GetMonitors()[0], countdown, _countdownCts.Token);
                }
                catch (OperationCanceledException)
                {
                    tbStatus.Text = Loc.S("已取消录制", "Cancelled");
                    return;
                }
                finally
                {
                    _countingDown = false;
                    _countdownCts.Dispose();
                    _countdownCts = null;
                }
            }

            var session = new RecordingSession(s, req);
            try
            {
                session.Start();
            }
            catch (Exception ex)
            {
                session.Dispose();
                tbStatus.Text = Loc.S("无法开始录制：", "Could not start: ") + ex.Message;
                MessageBox.Show(this, Loc.S("无法开始录制：", "Could not start recording: ") + ex.Message, Loc.S("茉莉录屏", "MoliRec"), MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            _session = session;
            _lastMixed = null;
            Hide();
            _bar = new FloatingBarWindow();
            _bar.PauseClicked += () => PauseResume();
            _bar.StopClicked += () => _ = StopRecordingAsync();
            _bar.MuteClicked += ToggleMute;
            _bar.ApplyLanguage();
            _bar.SetPaused(false);
            _bar.SetMuted(false);
            _bar.Show();
            Tray?.SetState(true, false);
            UpdateHint();
            UpdateRecordingUi();
            if (!session.HasMicAudio && s.MicrophoneEnabled)
                Tray?.ShowBalloon(Loc.S("茉莉录屏", "MoliRec"), Loc.S("未检测到可用麦克风，本次仅录制系统声音。", "No microphone available; recording system audio only."));
            if (!session.HasSystemAudio && s.SystemAudioEnabled)
                Tray?.ShowBalloon(Loc.S("茉莉录屏", "MoliRec"), Loc.S("未能采集系统声音，本次仅录制麦克风（如有）。", "System audio capture failed; recording microphone only."));
            _uiTimer.Start();
        }
        finally
        {
            _busyStarting = false;
        }
    }

    // ---------------- 录制状态 ----------------
    private void UpdateRecordingUi()
    {
        var session = _session;
        if (session == null) return;
        var t = session.Elapsed;
        var ts = t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes:00}:{t.Seconds:00}";
        btnStart.Content = Loc.S("结束录制 ", "Stop ") + ts;
        btnPause.Content = session.IsPaused ? Loc.S("继续", "Resume") : Loc.S("暂停", "Pause");
        btnPause.Visibility = Visibility.Visible;
        tbStatus.Text = session.IsPaused
            ? Loc.S("已暂停 · 按热键或悬浮条继续", "Paused · resume from the floating bar or hotkey")
            : Loc.S("录制中 · 悬浮条可暂停/静音/结束", "Recording · use the floating bar to pause, mute or stop");
        if (_bar != null)
        {
            _bar.SetTime(t);
            _bar.SetLevels(session.SystemLevel, session.MicLevel);
            _bar.SetNotice(session.IsCaptureStalled
                ? Loc.S("画面未更新，已自动暂停（全屏游戏请改无边框窗口）", "No new frames; paused (use Borderless Window for fullscreen games)")
                : null);
        }
        var notice = session.TakeNotice();
        if (!string.IsNullOrEmpty(notice))
        {
            tbStatus.Text = notice;
            Tray?.ShowBalloon(Loc.S("茉莉录屏", "MoliRec"), notice);
        }
    }

    private void PauseResume()
    {
        var session = _session;
        if (session == null) return;
        bool p = !session.IsPaused;
        session.SetPaused(p);
        _bar?.SetPaused(p);
        Tray?.SetState(true, p);
        UpdateRecordingUi();
    }

    private void ToggleMute()
    {
        var session = _session;
        if (session == null) return;
        bool m = !session.MicMuted;
        session.SetMicMuted(m);
        _bar?.SetMuted(m);
    }

    private void btnPause_Click(object sender, RoutedEventArgs e) => PauseResume();

    private async Task StopRecordingAsync()
    {
        if (_stopping) return;
        var session = _session;
        if (session == null) return;
        _stopping = true;
        _uiTimer.Stop();
        _session = null;
        try { _bar?.Close(); } catch { }
        _bar = null;
        btnStart.Content = Loc.S("正在保存…", "Saving…");
        btnStart.IsEnabled = false;
        btnPause.Visibility = Visibility.Collapsed;
        tbStatus.Text = Loc.S("正在保存录制文件…", "Saving recording…");

        // 长录像（几十分钟、几十 GB 的临时文件）合并音视频本身就可能花 1~2 分钟，
        // 因此不能再用固定的 45 秒超时打断保存；各内部清理步骤已有独立超时兜底，这里只做分钟级极端兜底。
        var startedAt = DateTime.UtcNow;
        string stage = Loc.S("正在整理录制文件…", "Finalizing recording…");
        _saveDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        RecordingResult res;
        try
        {
            var stopTask = session.StopAsync(s => { stage = s; });
            while (true)
            {
                var done = await Task.WhenAny(stopTask, Task.Delay(1000));
                if (done == stopTask)
                {
                    res = await stopTask;
                    break;
                }
                var elapsed = (DateTime.UtcNow - startedAt).TotalSeconds;
                if (elapsed > 1800) // 30 分钟极端兜底
                {
                    res = new RecordingResult
                    {
                        Success = false,
                        Error = Loc.S("保存超时（超过 30 分钟未完成）。临时文件已保留，下次启动会自动恢复。",
                                      "Saving timed out (>30 min). The temp files were kept and will be recovered on next launch."),
                    };
                    break;
                }
                tbStatus.Text = $"{stage}（{elapsed:0}s）";
            }
        }
        catch (Exception ex)
        {
            res = new RecordingResult { Success = false, Error = ex.Message };
        }
        finally
        {
            // 释放也可能涉及驱动调用，放后台并限时，避免界面再次卡死
            try { await Task.WhenAny(Task.Run(session.Dispose), Task.Delay(5000)); } catch { }
        }

        try
        {
            Tray?.SetState(false, false);
            btnStart.IsEnabled = true;
            btnStart.Content = Loc.S("开始录制", "Start recording");
            ShowMain();

            if (res.Success && !string.IsNullOrEmpty(res.FinalPath))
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
                _lastSaved = res.FinalPath;
                _lastMixed = res.MixedAudioPath;
                var sub = $"{MediaTools.FormatDuration(res.DurationSeconds)} · {MediaTools.FormatSize(res.SizeBytes)} · {res.Width}×{res.Height}" +
                          (res.MixedAudioPath != null ? Loc.S(" · 混合音频：", " · mixed audio: ") + Path.GetFileName(res.MixedAudioPath) : "");
                ShowSavedPanel(Loc.S("录制已保存", "Recording saved"), res.FinalPath!, sub);
                tbStatus.Text = "";
                Tray?.ShowBalloon(Loc.S("茉莉录屏", "MoliRec"), Loc.S("录制已保存：", "Saved: ") + Path.GetFileName(res.FinalPath));
                if (!string.IsNullOrEmpty(res.Warning))
                {
                    tbStatus.Text = res.Warning!;
                    Tray?.ShowBalloon(Loc.S("茉莉录屏", "MoliRec"), res.Warning!);
                }
                if (S.AutoOpenFolder) OpenFolderSelect(res.FinalPath!);
            }
            else
            {
                panelSaved.Visibility = Visibility.Collapsed;
                panelHint.Visibility = Visibility.Visible;
                tbStatus.Text = Loc.S("保存失败：", "Save failed: ") + (res.Error ?? "");
                MessageBox.Show(this, Loc.S("保存失败：", "Save failed: ") + (res.Error ?? ""), Loc.S("茉莉录屏", "MoliRec"), MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            UpdateHint();
        }
        finally
        {
            _stopping = false;
            _saveDone?.TrySetResult();
        }
    }

    private void ShowSavedPanel(string title, string path, string sub)
    {
        tbSavedTitle.Text = title;
        tbSavedPath.Text = path + (string.IsNullOrEmpty(sub) ? "" : "  ·  " + sub);
        panelSaved.Visibility = Visibility.Visible;
        panelHint.Visibility = Visibility.Collapsed;
    }

    public void ShowRecovered(List<string> files)
    {
        if (files.Count == 0) return;
        _lastSaved = files[0];
        ShowSavedPanel(Loc.S($"已自动恢复 {files.Count} 个上次未完成的录制", $"Recovered {files.Count} unfinished recording(s)"), files[0], files.Count > 1 ? $"+{files.Count - 1}" : "");
        tbStatus.Text = Loc.S("上次录制异常结束，已恢复为可播放文件。", "The previous session ended unexpectedly and was recovered.");
    }

    public void CheckUpdateSilently()
    {
        var repo = S.GitHubRepo;
        if (string.IsNullOrWhiteSpace(repo)) return;
        _ = Task.Run(async () =>
        {
            var cur = typeof(MainWindow).Assembly.GetName().Version ?? new Version(0, 1, 0);
            var r = await UpdateChecker.CheckAsync(repo, cur);
            if (r.ok && r.hasUpdate)
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    tbStatus.Text = Loc.S("发现新版本：", "Update available: ") + r.message;
                    Tray?.ShowBalloon(Loc.S("茉莉录屏", "MoliRec"), r.message);
                }));
            }
        });
    }

    // ---------------- 截图 / 历史 / 压缩 / 设置 ----------------
    private void btnShot_Click(object sender, RoutedEventArgs e)
    {
        cmShot.PlacementTarget = btnShot;
        cmShot.Placement = PlacementMode.Bottom;
        cmShot.IsOpen = true;
    }

    private void miShotFull_Click(object sender, RoutedEventArgs e)
    {
        try { OnScreenshotSaved(ScreenshotService.Capture(null)); }
        catch (Exception ex) { tbStatus.Text = Loc.S("截图失败：", "Screenshot failed: ") + ex.Message; }
    }

    private async void miShotRegion_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Native.GetCursorPos(out var pt);
            var mon = Native.GetMonitorFromPoint(pt.X, pt.Y);
            var rect = await RegionSelectorWindow.SelectAsync(mon, Loc.S("拖拽选择截图区域，松开即截图 · Esc 取消", "Drag to capture an area · Esc to cancel"));
            if (rect == null || !rect.Value.IsValid) return;
            OnScreenshotSaved(ScreenshotService.Capture(rect));
        }
        catch (Exception ex) { tbStatus.Text = Loc.S("截图失败：", "Screenshot failed: ") + ex.Message; }
    }

    private void OnScreenshotSaved(string path)
    {
        _lastSaved = path;
        ShowSavedPanel(Loc.S("截图已保存", "Screenshot saved"), path, "");
        tbStatus.Text = "";
        if (S.AutoOpenFolder) OpenFolderSelect(path);
    }

    private void btnHistory_Click(object sender, RoutedEventArgs e)
    {
        var w = new HistoryWindow { Owner = IsVisible ? this : null };
        w.ShowDialog();
    }

    private void btnCompress_Click(object sender, RoutedEventArgs e)
    {
        string? initial = _lastSaved != null && _lastSaved.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) && File.Exists(_lastSaved) ? _lastSaved : null;
        var w = new CompressWindow(initial) { Owner = IsVisible ? this : null };
        w.ShowDialog();
    }

    private void btnSettings_Click(object sender, RoutedEventArgs e)
    {
        var w = new SettingsWindow { Owner = IsVisible ? this : null };
        w.ShowDialog();
        OnSettingsChanged();
    }

    private void btnOpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(_lastSaved)) OpenFolderSelect(_lastSaved);
        else OpenFolderSelect(null);
    }

    private void btnCopyPath_Click(object sender, RoutedEventArgs e)
    {
        var p = _lastSaved ?? S.SaveDirectory;
        try
        {
            Clipboard.SetText(p);
            tbStatus.Text = Loc.S("已复制路径到剪贴板", "Path copied to clipboard");
        }
        catch { }
    }

    private void OpenFolderSelect(string? path)
    {
        try
        {
            if (!string.IsNullOrEmpty(path) && File.Exists(path))
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
            else
            {
                AppPaths.EnsureDir(S.SaveDirectory);
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{S.SaveDirectory}\"") { UseShellExecute = true });
            }
        }
        catch { }
    }

    // ---------------- 公开操作（托盘 / 退出） ----------------
    public void ShowMain()
    {
        try
        {
            if (!IsVisible) Show();
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
            Topmost = true; Topmost = false;
        }
        catch { }
    }

    public void ToggleRecordFromTray()
    {
        if (_session != null) _ = StopRecordingAsync();
        else _ = StartFlowAsync();
    }

    public void PauseFromTray() => PauseResume();
    public void StopFromTray() { if (_session != null) _ = StopRecordingAsync(); }
    public void ScreenshotFullFromTray() => miShotFull_Click(this, new RoutedEventArgs());
    public void ScreenshotRegionFromTray() => miShotRegion_Click(this, new RoutedEventArgs());
    public void ToggleCameraFromTray()
    {
        _loading = true; chkCamera.IsChecked = !(chkCamera.IsChecked == true); _loading = false;
        bool on = chkCamera.IsChecked == true;
        S.CameraEnabled = on; SettingsService.Save();
        if (on) _ = OpenCameraAsync(); else CloseCamera();
    }
    public void ToggleMagnifierFromTray()
    {
        _loading = true; chkMagnifier.IsChecked = !(chkMagnifier.IsChecked == true); _loading = false;
        bool on = chkMagnifier.IsChecked == true;
        S.MagnifierEnabled = on; SettingsService.Save();
        if (on) OpenMagnifier(); else CloseMagnifier();
    }
    public void OpenSaveFolderFromTray() => OpenFolderSelect(null);

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_exiting) return;
        e.Cancel = true;
        Hide();
        if (!_trayHintShown)
        {
            _trayHintShown = true;
            Tray?.ShowBalloon(Loc.S("茉莉录屏", "MoliRec"), Loc.S("已最小化到系统托盘，双击托盘图标可重新打开。", "Minimized to tray. Double-click the tray icon to reopen."));
        }
    }

    public async Task PrepareExitAsync()
    {
        _exiting = true;
        _uiTimer.Stop();
        try { if (_session != null) await StopRecordingAsync(); } catch { }
        // 正在保存/合并大文件时用户点了退出：等保存完成（最多 5 分钟），避免把保存到一半的任务打断
        try
        {
            var saving = _saveDone;
            if (saving != null && !saving.Task.IsCompleted)
                await Task.WhenAny(saving.Task, Task.Delay(TimeSpan.FromMinutes(5)));
        }
        catch { }
        try { _countdownCts?.Cancel(); } catch { }
        CloseCamera();
        CloseMagnifier();
        try { _bar?.Close(); } catch { }
        try { _hotkeys?.Dispose(); } catch { }
        Tray?.Dispose();
        try { Close(); } catch { }
    }
}

using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using WinForms = System.Windows.Forms;

namespace MoliRec;

public partial class SettingsWindow : Window
{
    private AppSettings S => SettingsService.Current;
    private readonly int[] _fpsValues = { 30, 60 };
    private readonly string[] _qualityKeys = { "standard", "high", "ultra" };
    private readonly string[] _captureKeys = { "wgc", "dxgi" };
    private readonly int[] _countdownValues = { 0, 3, 5 };
    private readonly string[] _langKeys = { "zh", "en" };
    private readonly string[] _themeKeys = { "system", "light", "dark" };
    private readonly List<string> _micNames = new();
    private AudioTester? _tester;
    private readonly DispatcherTimer _meterTimer = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private bool _loading = true;

    public SettingsWindow()
    {
        InitializeComponent();
        _meterTimer.Tick += (_, _) => UpdateMeters();
        LoadUi();
        _loading = false;
    }

    private void LoadUi()
    {
        tbSaveDir.Text = S.SaveDirectory;
        tbPrefix.Text = S.FileNamePrefix;

        cbFps.Items.Clear();
        foreach (var f in _fpsValues) cbFps.Items.Add($"{f} fps");
        cbFps.SelectedIndex = S.Fps == 60 ? 1 : 0;

        cbQuality.Items.Clear();
        cbQuality.Items.Add(Loc.S("标准（文件更小）", "Standard (smaller file)"));
        cbQuality.Items.Add(Loc.S("高清（推荐）", "High (recommended)"));
        cbQuality.Items.Add(Loc.S("极高（更清晰）", "Ultra (best quality)"));
        cbQuality.SelectedIndex = S.Quality switch { "standard" => 0, "ultra" => 2, _ => 1 };

        cbCapture.Items.Clear();
        cbCapture.Items.Add(Loc.S("标准（推荐）", "Standard (recommended)"));
        cbCapture.Items.Add(Loc.S("兼容模式（DXGI，尝试录独占全屏游戏）", "Compatible (DXGI, for exclusive fullscreen)"));
        cbCapture.SelectedIndex = string.Equals(S.CaptureBackend, "dxgi", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        cbCapture.ToolTip = Loc.S(
            "标准使用 Windows Graphics Capture，稳定且支持窗口录制、鼠标指针。\n兼容模式使用 DXGI 桌面复制：不注入游戏、无反作弊风险，可尝试录制部分全屏独占游戏（是否成功取决于显卡驱动和游戏）；仅支持整屏/区域录制，不显示鼠标指针，画面长时间不更新时仍会自动暂停并提示。",
            "Standard uses Windows Graphics Capture (stable, supports window capture and cursor).\nCompatible uses DXGI Desktop Duplication: no injection and no anti-cheat risk; may capture some exclusive fullscreen games depending on GPU driver/game. Monitor/region only, no cursor; auto-pause still applies when frames stop.");

        cbCountdown.Items.Clear();
        foreach (var c in _countdownValues) cbCountdown.Items.Add(c == 0 ? Loc.S("不倒数", "Off") : Loc.S($"{c} 秒", $"{c} s"));
        cbCountdown.SelectedIndex = Math.Max(0, Array.IndexOf(_countdownValues, S.CountdownSeconds));

        chkCursor.IsChecked = S.RecordCursor;
        chkAutoOpen.IsChecked = S.AutoOpenFolder;

        chkSystemAudio.IsChecked = S.SystemAudioEnabled;
        chkMicAudio.IsChecked = S.MicrophoneEnabled;
        chkMixFile.IsChecked = S.MixAudioFile;
        slSysVol.Value = Math.Clamp(S.SystemVolume * 100, 0, 150);
        slMicVol.Value = Math.Clamp(S.MicVolume * 100, 0, 150);
        tbSysVol.Text = $"{slSysVol.Value:0}%";
        tbMicVol.Text = $"{slMicVol.Value:0}%";

        cbMicDevice.Items.Clear();
        _micNames.Clear();
        _micNames.AddRange(AudioDevices.GetInputDeviceNames());
        cbMicDevice.Items.Add(Loc.S("自动（系统默认麦克风）", "Automatic (system default)"));
        foreach (var n in _micNames) cbMicDevice.Items.Add(n);
        int micIdx = 0;
        if (!string.IsNullOrWhiteSpace(S.MicDeviceName))
        {
            int i = _micNames.FindIndex(x => string.Equals(x, S.MicDeviceName, StringComparison.OrdinalIgnoreCase));
            if (i >= 0) micIdx = i + 1;
        }
        cbMicDevice.SelectedIndex = micIdx;

        tbHotkeyToggle.Text = S.HotkeyToggle;
        tbHotkeyPause.Text = S.HotkeyPause;
        tbHotkeyStop.Text = S.HotkeyStop;
        chkHotkeys.IsChecked = S.HotkeysEnabled;

        cbLang.Items.Clear();
        cbLang.Items.Add("简体中文");
        cbLang.Items.Add("English");
        cbLang.SelectedIndex = S.Language == "en" ? 1 : 0;

        cbTheme.Items.Clear();
        cbTheme.Items.Add(Loc.S("跟随系统", "Follow system"));
        cbTheme.Items.Add(Loc.S("浅色", "Light"));
        cbTheme.Items.Add(Loc.S("深色", "Dark"));
        cbTheme.SelectedIndex = S.Theme switch { "light" => 1, "dark" => 2, _ => 0 };

        var ver = typeof(SettingsWindow).Assembly.GetName().Version ?? new Version(0, 1, 0);
        tbVersion.Text = $"茉莉录屏 v{ver.Major}.{ver.Minor}.{ver.Build}";
        tbRepo.Text = S.GitHubRepo;
        tbAbout.Text = Loc.S("茉莉录屏 · 免费开源（GPL-3.0）· 本地录制，不联网、不上传、无广告。采用 Windows.Graphics.Capture + WASAPI + FFmpeg。",
            "MoliRec · free & open source (GPL-3.0) · records locally, no network, no uploads, no ads. Built on Windows.Graphics.Capture + WASAPI + FFmpeg.");
        Loc.Apply(this);
    }

    private void Volume_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (tbSysVol == null || tbMicVol == null) return;
        tbSysVol.Text = $"{slSysVol.Value:0}%";
        tbMicVol.Text = $"{slMicVol.Value:0}%";
    }

    private void btnBrowseDir_Click(object sender, RoutedEventArgs e)
    {
        using var dlg = new WinForms.FolderBrowserDialog
        {
            SelectedPath = tbSaveDir.Text,
            Description = Loc.S("选择录制文件保存文件夹", "Choose the folder for recordings"),
            UseDescriptionForTitle = true,
        };
        if (dlg.ShowDialog() == WinForms.DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.SelectedPath))
            tbSaveDir.Text = dlg.SelectedPath;
    }

    private string SelectedMicName()
    {
        int i = cbMicDevice.SelectedIndex;
        if (i <= 0) return "";
        return i - 1 < _micNames.Count ? _micNames[i - 1] : "";
    }

    private void btnTest_Click(object sender, RoutedEventArgs e)
    {
        if (_tester != null) { StopTest(); return; }
        _tester = new AudioTester();
        _tester.Start(SelectedMicName());
        _meterTimer.Start();
        btnTest.Content = Loc.S("停止检测", "Stop test");
    }

    private void UpdateMeters()
    {
        if (_tester == null) return;
        _tester.Tick();
        pbSys.Value = Math.Clamp(_tester.SystemLevel * 100, 0, 100);
        pbMic.Value = Math.Clamp(_tester.MicLevel * 100, 0, 100);
        tbSysState.Text = !_tester.SystemRunning ? Loc.S("不可用", "N/A")
            : _tester.SystemLevel > 0.02f ? Loc.S("有声", "Live") : Loc.S("安静", "Quiet");
        tbMicState.Text = !_tester.MicRunning ? Loc.S("未检测到", "No mic")
            : _tester.MicLevel > 0.02f ? Loc.S("有声", "Live") : Loc.S("安静", "Quiet");
    }

    private void StopTest()
    {
        _meterTimer.Stop();
        try { _tester?.Dispose(); } catch { }
        _tester = null;
        pbSys.Value = 0; pbMic.Value = 0;
        tbSysState.Text = "—"; tbMicState.Text = "—";
        btnTest.Content = Loc.S("开始检测", "Start test");
    }

    private void Window_Closed(object? sender, EventArgs e) => StopTest();

    private void btnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void btnSave_Click(object sender, RoutedEventArgs e)
    {
        string prefix = tbPrefix.Text.Trim();
        if (string.IsNullOrEmpty(prefix)) prefix = "茉莉录屏";
        string dir = tbSaveDir.Text.Trim();
        if (string.IsNullOrEmpty(dir)) dir = AppPaths.DefaultSaveDirectory;

        string toggle = tbHotkeyToggle.Text.Trim().Replace(" ", "");
        string pause = tbHotkeyPause.Text.Trim().Replace(" ", "");
        string stop = tbHotkeyStop.Text.Trim().Replace(" ", "");
        if (chkHotkeys.IsChecked == true)
        {
            if (!HotkeyManager.TryParse(toggle, out _, out _)) { MessageBox.Show(this, Loc.S("“开始/结束”快捷键格式无效，示例：Ctrl+Alt+R 或 F9", "Invalid Start/Stop hotkey. Example: Ctrl+Alt+R or F9"), "MoliRec"); return; }
            if (!HotkeyManager.TryParse(pause, out _, out _)) { MessageBox.Show(this, Loc.S("“暂停/继续”快捷键格式无效，示例：Ctrl+Alt+P 或 F10", "Invalid Pause hotkey. Example: Ctrl+Alt+P or F10"), "MoliRec"); return; }
            if (!HotkeyManager.TryParse(stop, out _, out _)) { MessageBox.Show(this, Loc.S("“停止并保存”快捷键格式无效，示例：Ctrl+Alt+S 或 F11", "Invalid Stop hotkey. Example: Ctrl+Alt+S or F11"), "MoliRec"); return; }
        }

        S.SaveDirectory = dir;
        S.FileNamePrefix = prefix;
        S.Fps = _fpsValues[Math.Clamp(cbFps.SelectedIndex, 0, 1)];
        S.Quality = _qualityKeys[Math.Clamp(cbQuality.SelectedIndex, 0, 2)];
        S.CaptureBackend = _captureKeys[Math.Clamp(cbCapture.SelectedIndex, 0, 1)];
        S.CountdownSeconds = _countdownValues[Math.Clamp(cbCountdown.SelectedIndex, 0, 2)];
        S.RecordCursor = chkCursor.IsChecked == true;
        S.AutoOpenFolder = chkAutoOpen.IsChecked == true;
        S.SystemAudioEnabled = chkSystemAudio.IsChecked == true;
        S.SystemVolume = Math.Round(slSysVol.Value / 100.0, 2);
        S.MicrophoneEnabled = chkMicAudio.IsChecked == true;
        S.MicDeviceName = SelectedMicName();
        S.MicVolume = Math.Round(slMicVol.Value / 100.0, 2);
        S.MixAudioFile = chkMixFile.IsChecked == true;
        S.HotkeyToggle = toggle;
        S.HotkeyPause = pause;
        S.HotkeyStop = stop;
        S.HotkeysEnabled = chkHotkeys.IsChecked == true;
        S.Language = _langKeys[Math.Clamp(cbLang.SelectedIndex, 0, 1)];
        S.Theme = _themeKeys[Math.Clamp(cbTheme.SelectedIndex, 0, 2)];
        S.GitHubRepo = tbRepo.Text.Trim();
        SettingsService.Save();

        Loc.SetLanguage(S.Language);
        ThemeService.Apply(S.Theme);
        DialogResult = true;
        Close();
    }

    private async void btnCheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        btnCheckUpdate.IsEnabled = false;
        tbUpdateResult.Text = Loc.S("正在检查…", "Checking…");
        try
        {
            var cur = typeof(SettingsWindow).Assembly.GetName().Version ?? new Version(0, 1, 0);
            var r = await UpdateChecker.CheckAsync(tbRepo.Text.Trim(), cur);
            tbUpdateResult.Text = r.message;
            if (r.ok && r.hasUpdate && !string.IsNullOrEmpty(r.url))
            {
                var ans = MessageBox.Show(this, r.message + "\n\n" + Loc.S("是否打开下载页面？", "Open the download page?"), Loc.S("茉莉录屏", "MoliRec"), MessageBoxButton.YesNo, MessageBoxImage.Information);
                if (ans == MessageBoxResult.Yes)
                    Process.Start(new ProcessStartInfo(r.url) { UseShellExecute = true });
            }
        }
        finally { btnCheckUpdate.IsEnabled = true; }
    }
}

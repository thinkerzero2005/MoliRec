using System.Threading;
using System.Windows;

namespace MoliRec;

public partial class App : Application
{
    private Mutex? _mutex;
    private MainWindow? _main;
    private TrayService? _tray;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        SettingsService.Load();
        HistoryService.Load();
        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        if (e.Args.Any(a => string.Equals(a, "--cli", StringComparison.OrdinalIgnoreCase)))
        {
            int code = await CliRunner.RunAsync(e.Args);
            Shutdown(code);
            return;
        }

        _mutex = new Mutex(true, "Local\\MoliRec_SingleInstance", out bool createdNew);
        if (!createdNew)
        {
            MessageBox.Show(Loc.S("茉莉录屏已经在运行，请在系统托盘（右下角）双击图标打开。", "MoliRec is already running. Double-click its icon in the system tray to open it."), Loc.S("茉莉录屏", "MoliRec"), MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown(0);
            return;
        }

        ThemeService.Apply(SettingsService.Current.Theme);
        Loc.SetLanguage(SettingsService.Current.Language);

        _main = new MainWindow();
        _tray = new TrayService(
            showMain: () => _main.ShowMain(),
            toggle: () => _main.ToggleRecordFromTray(),
            pause: () => _main.PauseFromTray(),
            stop: () => _main.StopFromTray(),
            shotFull: () => _main.ScreenshotFullFromTray(),
            shotRegion: () => _main.ScreenshotRegionFromTray(),
            openFolder: () => _main.OpenSaveFolderFromTray(),
            exit: () => { _ = ExitAppAsync(); },
            toggleCamera: () => _main.ToggleCameraFromTray(),
            toggleMagnifier: () => _main.ToggleMagnifierFromTray());
        _main.Tray = _tray;
        _main.ExitRequested = () => { _ = ExitAppAsync(); };
        Loc.LanguageChanged += () => _tray?.Rebuild();
        _main.Show();
        _main.CheckUpdateSilently();

        // 启动时扫描上次未完成的录制并自动恢复
        _ = Task.Run(async () =>
        {
            var files = await RecoveryService.RecoverPendingAsync();
            if (files.Count > 0)
                Dispatcher.BeginInvoke(new Action(() => _main?.ShowRecovered(files)));
        });
    }

    private async Task ExitAppAsync()
    {
        try { if (_main != null) await _main.PrepareExitAsync(); } catch { }
        try { _tray?.Dispose(); } catch { }
        try { _mutex?.ReleaseMutex(); } catch { }
        Shutdown(0);
    }
}

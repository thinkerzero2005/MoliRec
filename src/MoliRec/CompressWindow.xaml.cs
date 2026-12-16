using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace MoliRec;

public partial class CompressWindow : Window
{
    private readonly int[] _bitrates = { 1200, 2000, 3000, 5000, 0 };
    private readonly int[] _heights = { 720, 720, 1080, 0, 0 };
    private readonly int[] _heightOptions = { 0, 1080, 720, 480 };
    private bool _loading = true;
    private bool _busy;
    private string? _lastOutput;

    public CompressWindow(string? initialFile)
    {
        InitializeComponent();
        cbHeight.Items.Add(Loc.S("保持原始分辨率", "Keep original"));
        cbHeight.Items.Add("1080p");
        cbHeight.Items.Add("720p");
        cbHeight.Items.Add("480p");
        cbPreset.Items.Add(Loc.S("省流量：720p · 1200 kbps", "Data saver: 720p · 1200 kbps"));
        cbPreset.Items.Add(Loc.S("均衡：720p · 2000 kbps（推荐）", "Balanced: 720p · 2000 kbps (recommended)"));
        cbPreset.Items.Add(Loc.S("清晰：1080p · 3000 kbps", "Clear: 1080p · 3000 kbps"));
        cbPreset.Items.Add(Loc.S("高码率：原始分辨率 · 5000 kbps", "High: original size · 5000 kbps"));
        cbPreset.Items.Add(Loc.S("自定义（手动填写码率与分辨率）", "Custom (set bitrate and resolution)"));
        cbPreset.SelectedIndex = 1;
        ApplyPreset(1);
        if (!string.IsNullOrWhiteSpace(initialFile)) tbInput.Text = initialFile;
        Loc.Apply(this);
        _loading = false;
    }

    private void ApplyPreset(int idx)
    {
        if (idx < 0 || idx >= _bitrates.Length) return;
        bool custom = idx == 4;
        tbBitrate.IsEnabled = custom;
        cbHeight.IsEnabled = custom;
        if (!custom)
        {
            tbBitrate.Text = _bitrates[idx].ToString();
            int hi = Array.IndexOf(_heightOptions, _heights[idx]);
            cbHeight.SelectedIndex = hi < 0 ? 0 : hi;
        }
        else if (string.IsNullOrWhiteSpace(tbBitrate.Text) || !int.TryParse(tbBitrate.Text, out _))
        {
            tbBitrate.Text = "1500";
            cbHeight.SelectedIndex = 2;
        }
    }

    private void cbPreset_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        ApplyPreset(cbPreset.SelectedIndex);
    }

    private void btnBrowse_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = Loc.S("选择要压缩的视频", "Choose a video"),
            Filter = Loc.S("视频文件|*.mp4;*.mkv;*.mov;*.webm;*.avi;*.flv|所有文件|*.*", "Video files|*.mp4;*.mkv;*.mov;*.webm;*.avi;*.flv|All files|*.*"),
        };
        if (dlg.ShowDialog(this) == true) tbInput.Text = dlg.FileName;
    }

    private static string BuildOutputPath(string input)
    {
        var dir = Path.GetDirectoryName(input) ?? "";
        var baseName = Path.GetFileNameWithoutExtension(input);
        var ext = Path.GetExtension(input);
        if (string.IsNullOrEmpty(ext)) ext = ".mp4";
        var p = Path.Combine(dir, baseName + "_压缩" + ".mp4");
        int n = 1;
        while (File.Exists(p))
        {
            p = Path.Combine(dir, baseName + "_压缩" + (n == 1 ? "" : "_" + n) + ".mp4");
            n++;
        }
        return p;
    }

    private async void btnStart_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var input = tbInput.Text.Trim().Trim('"');
        if (string.IsNullOrEmpty(input) || !File.Exists(input))
        {
            MessageBox.Show(this, Loc.S("请选择一个存在的视频文件。", "Please choose an existing video file."), Loc.S("茉莉录屏", "MoliRec"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (!int.TryParse(tbBitrate.Text.Trim(), out var bitrate) || bitrate < 100 || bitrate > 50000)
        {
            MessageBox.Show(this, Loc.S("码率请填写 100–50000 之间的整数（单位 kbps）。", "Bitrate must be an integer between 100 and 50000 (kbps)."), Loc.S("茉莉录屏", "MoliRec"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        int height = cbHeight.SelectedIndex >= 0 && cbHeight.SelectedIndex < _heightOptions.Length ? _heightOptions[cbHeight.SelectedIndex] : 0;

        _busy = true;
        btnStart.IsEnabled = false;
        btnOpenFolder.IsEnabled = false;
        pb.Visibility = Visibility.Visible;
        tbResult.Text = Loc.S("正在压缩，视频越长耗时越久，请稍候…", "Compressing… this may take a while for long videos.");
        var output = BuildOutputPath(input);
        try
        {
            var before = new FileInfo(input).Length;
            var (ok, err) = await MediaTools.CompressAsync(input, output, bitrate, height);
            if (ok)
            {
                _lastOutput = output;
                var after = new FileInfo(output).Length;
                var dur = await MediaTools.ProbeDurationAsync(output);
                HistoryService.Add(new HistoryEntry { Path = output, CreatedAt = DateTime.Now, SizeBytes = after, Kind = "video", DurationSeconds = dur });
                tbResult.Text = Loc.S(
                    $"完成：{Path.GetFileName(output)}\n{MediaTools.FormatSize(before)} → {MediaTools.FormatSize(after)}（码率 {bitrate} kbps，分辨率 {(height == 0 ? Loc.S("原始", "original") : height + "p")}）\n保存位置：{output}",
                    $"Done: {Path.GetFileName(output)}\n{MediaTools.FormatSize(before)} → {MediaTools.FormatSize(after)} (bitrate {bitrate} kbps, {(height == 0 ? "original" : height + "p")})\nSaved to: {output}");
                btnOpenFolder.IsEnabled = true;
            }
            else
            {
                tbResult.Text = Loc.S("压缩失败：", "Compression failed: ") + err;
            }
        }
        finally
        {
            pb.Visibility = Visibility.Collapsed;
            btnStart.IsEnabled = true;
            _busy = false;
        }
    }

    private void btnOpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(_lastOutput) && File.Exists(_lastOutput))
        {
            try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{_lastOutput}\"") { UseShellExecute = true }); } catch { }
        }
    }

    private void btnClose_Click(object sender, RoutedEventArgs e) => Close();
}

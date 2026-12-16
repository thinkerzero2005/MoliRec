using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;

namespace MoliRec;

public class HistoryRow
{
    public string Path { get; set; } = "";
    public string TimeText { get; set; } = "";
    public string Name { get; set; } = "";
    public string DurationText { get; set; } = "";
    public string SizeText { get; set; } = "";
    public string KindText { get; set; } = "";
    public string NoteText { get; set; } = "";
}

public partial class HistoryWindow : Window
{
    private List<HistoryRow> _rows = new();
    private bool _busy;

    public HistoryWindow()
    {
        InitializeComponent();
        colTime.Header = Loc.S("时间", "Time");
        colName.Header = Loc.S("文件", "File");
        colDuration.Header = Loc.S("时长", "Length");
        colSize.Header = Loc.S("大小", "Size");
        colKind.Header = Loc.S("类型", "Type");
        colTime.Binding = new Binding(nameof(HistoryRow.TimeText));
        colName.Binding = new Binding(nameof(HistoryRow.Name));
        colDuration.Binding = new Binding(nameof(HistoryRow.DurationText));
        colSize.Binding = new Binding(nameof(HistoryRow.SizeText));
        colKind.Binding = new Binding(nameof(HistoryRow.KindText));
        Loc.Apply(this);
        Reload();
    }

    private void Reload()
    {
        _rows = new List<HistoryRow>();
        foreach (var e in HistoryService.Entries)
        {
            string note = "";
            if (!string.IsNullOrEmpty(e.MixedAudioPath)) note = Loc.S("含混合音频 ", "mix ") + System.IO.Path.GetFileName(e.MixedAudioPath);
            if (e.Note == "recovered") note = (note + " " + Loc.S("自动恢复", "recovered")).Trim();
            _rows.Add(new HistoryRow
            {
                Path = e.Path,
                TimeText = e.CreatedAt.ToString("yyyy-MM-dd HH:mm"),
                Name = System.IO.Path.GetFileName(e.Path) + (note.Length > 0 ? $"  [{note}]" : ""),
                DurationText = e.DurationSeconds > 0 ? MediaTools.FormatDuration(e.DurationSeconds) : "",
                SizeText = e.SizeBytes > 0 ? MediaTools.FormatSize(e.SizeBytes) : "",
                KindText = e.Kind == "screenshot" ? Loc.S("截图", "Image") : e.Kind == "audio" ? Loc.S("音频", "Audio") : Loc.S("视频", "Video"),
                NoteText = note,
            });
        }
        grid.ItemsSource = _rows;
        if (_rows.Count == 0) tbStatus.Text = Loc.S("还没有录制记录。", "No recordings yet.");
        else tbStatus.Text = Loc.S($"共 {_rows.Count} 条记录（文件保存在原位置，这里只记录路径）。", $"{_rows.Count} item(s). Files stay where they were saved.");
    }

    private HistoryRow? Sel => grid.SelectedItem as HistoryRow;

    private bool CheckSelected()
    {
        if (Sel == null) { tbStatus.Text = Loc.S("请先在列表中选择一项。", "Select an item first."); return false; }
        if (!File.Exists(Sel.Path)) { tbStatus.Text = Loc.S("文件已不存在：", "File no longer exists: ") + Sel.Path; return false; }
        return true;
    }

    private void btnRefresh_Click(object sender, RoutedEventArgs e) => Reload();

    private void grid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (CheckSelected()) OpenFile(Sel!.Path);
    }

    private void OpenFile(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception ex) { tbStatus.Text = ex.Message; }
    }

    private void ShowInFolder(string path)
    {
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true }); }
        catch (Exception ex) { tbStatus.Text = ex.Message; }
    }

    private void btnOpen_Click(object sender, RoutedEventArgs e) { if (CheckSelected()) OpenFile(Sel!.Path); }
    private void btnFolder_Click(object sender, RoutedEventArgs e) { if (CheckSelected()) ShowInFolder(Sel!.Path); }

    private void btnCopy_Click(object sender, RoutedEventArgs e)
    {
        if (!CheckSelected()) return;
        try { Clipboard.SetText(Sel!.Path); tbStatus.Text = Loc.S("路径已复制：", "Copied: ") + Sel.Path; } catch { }
    }

    private void btnDelete_Click(object sender, RoutedEventArgs e)
    {
        if (Sel == null) return;
        HistoryService.Remove(Sel.Path);
        tbStatus.Text = Loc.S("已删除记录（磁盘上的文件仍然保留）。", "Record removed (the file on disk is kept).");
        Reload();
    }

    private async Task ConvertAsync(string kind)
    {
        if (_busy || !CheckSelected()) return;
        var path = Sel!.Path;
        if (path.EndsWith(".png", StringComparison.OrdinalIgnoreCase) && kind != "mkv")
        {
            tbStatus.Text = Loc.S("截图不支持该转换，请选择视频文件。", "Screenshots cannot be converted. Pick a video.");
            return;
        }
        _busy = true;
        tbStatus.Text = Loc.S("正在转换，请稍候…（WebM 较慢）", "Converting… (WebM takes longer)");
        try
        {
            var (ok, outPath, err) = await MediaTools.ConvertAsync(path, kind);
            tbStatus.Text = ok
                ? Loc.S("已导出：", "Exported: ") + outPath
                : Loc.S("转换失败：", "Convert failed: ") + err;
            if (ok)
            {
                var fi = new FileInfo(outPath);
                var dur = await MediaTools.ProbeDurationAsync(outPath);
                bool isAudio = kind == "m4a" || kind == "mp3";
                HistoryService.Add(new HistoryEntry { Path = outPath, CreatedAt = DateTime.Now, SizeBytes = fi.Length, Kind = isAudio ? "audio" : "video", DurationSeconds = dur });
                Reload();
                tbStatus.Text = Loc.S("已导出：", "Exported: ") + outPath;
            }
        }
        finally { _busy = false; }
    }

    private async void btnWebm_Click(object sender, RoutedEventArgs e) => await ConvertAsync("webm");
    private async void btnMkv_Click(object sender, RoutedEventArgs e) => await ConvertAsync("mkv");
    private async void btnM4a_Click(object sender, RoutedEventArgs e) => await ConvertAsync("m4a");
    private async void btnMp3_Click(object sender, RoutedEventArgs e) => await ConvertAsync("mp3");

    private void btnCompressThis_Click(object sender, RoutedEventArgs e)
    {
        if (!CheckSelected()) return;
        var w = new CompressWindow(Sel!.Path) { Owner = this };
        w.ShowDialog();
    }
}

using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace MoliRec;

/// <summary>
/// 极简双语：用 "中文|English" 形式的 Tag 或直接调用 Loc.S(zh, en)。
/// </summary>
public static class Loc
{
    public static string Lang { get; private set; } = "zh";
    public static event Action? LanguageChanged;

    public static void SetLanguage(string lang)
    {
        var l = string.Equals(lang, "en", StringComparison.OrdinalIgnoreCase) ? "en" : "zh";
        if (l == Lang) return;
        Lang = l;
        LanguageChanged?.Invoke();
    }

    public static string S(string zh, string en) => Lang == "en" ? en : zh;

    public static string Pick(string tag)
    {
        if (string.IsNullOrEmpty(tag)) return "";
        var i = tag.IndexOf('|');
        if (i < 0) return tag;
        return Lang == "en" ? tag[(i + 1)..] : tag[..i];
    }

    /// <summary>遍历逻辑树，把 Tag 为 "中文|English" 的控件文本刷新为当前语言。</summary>
    public static void Apply(DependencyObject root)
    {
        if (root is FrameworkElement fe && fe.Tag is string tag && tag.Contains('|'))
        {
            var text = Pick(tag);
            switch (root)
            {
                case TextBlock tb: tb.Text = text; break;
                case Window w: w.Title = text; break;
                case ToolTip tt: tt.Content = text; break;
                case HeaderedContentControl hcc: hcc.Header = text; break;
                case HeaderedItemsControl hic: hic.Header = text; break;
                case ContentControl cc: cc.Content = text; break;
            }
        }
        foreach (var child in LogicalTreeHelper.GetChildren(root))
        {
            if (child is DependencyObject d) Apply(d);
        }
    }
}

using System.Text.RegularExpressions;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;

namespace AirBridge.Desktop.Services;

/// <summary>Tiny Markdown → RichTextBlock renderer for the bundled legal documents (headings, paragraphs, lists, bold, code, links).</summary>
public static partial class Markdown
{
    [GeneratedRegex(@"\*\*(.+?)\*\*|`([^`]+)`|\[([^\]]+)\]\(([^)\s]+)\)")]
    private static partial Regex Inline();

    public static RichTextBlock Render(string md)
    {
        var rtb = new RichTextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, LineHeight = 22 };
        var para = new List<string>();

        void FlushPara()
        {
            if (para.Count == 0) return;
            var p = new Paragraph { Margin = new Thickness(0, 0, 0, 10) };
            AddInlines(p.Inlines, string.Join(' ', para));
            rtb.Blocks.Add(p);
            para.Clear();
        }

        foreach (var raw in md.Replace("\r", "").Split('\n'))
        {
            var line = raw.TrimEnd();
            if (line.Length == 0) { FlushPara(); continue; }
            var h = line.TakeWhile(c => c == '#').Count();
            if (h is >= 1 and <= 4 && line.Length > h && line[h] == ' ')
            {
                FlushPara();
                var p = new Paragraph
                {
                    FontSize = h switch { 1 => 26, 2 => 19, _ => 16 },
                    FontWeight = h <= 2 ? FontWeights.SemiBold : FontWeights.SemiBold,
                    Margin = new Thickness(0, h == 1 ? 0 : 14, 0, 8),
                };
                AddInlines(p.Inlines, line[(h + 1)..]);
                rtb.Blocks.Add(p);
                continue;
            }
            var t = line.TrimStart();
            if (t.StartsWith("- ") || t.StartsWith("* "))
            {
                FlushPara();
                var indent = (line.Length - t.Length) / 2;
                var p = new Paragraph { Margin = new Thickness(12 + indent * 16, 0, 0, 4), TextIndent = -12 };
                p.Inlines.Add(new Run { Text = "•  " });
                AddInlines(p.Inlines, t[2..]);
                rtb.Blocks.Add(p);
                continue;
            }
            para.Add(t);
        }
        FlushPara();
        return rtb;
    }

    static void AddInlines(InlineCollection target, string text)
    {
        var pos = 0;
        foreach (Match m in Inline().Matches(text))
        {
            if (m.Index > pos) target.Add(new Run { Text = text[pos..m.Index] });
            if (m.Groups[1].Success) target.Add(new Bold { Inlines = { new Run { Text = m.Groups[1].Value } } });
            else if (m.Groups[2].Success) target.Add(new Run { Text = m.Groups[2].Value, FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas") });
            else
            {
                var url = m.Groups[4].Value;
                if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme is "https" or "http" or "mailto"))
                    target.Add(new Hyperlink { NavigateUri = uri, Inlines = { new Run { Text = m.Groups[3].Value } } });
                else target.Add(new Run { Text = m.Groups[3].Value });
            }
            pos = m.Index + m.Length;
        }
        if (pos < text.Length) target.Add(new Run { Text = text[pos..] });
    }
}

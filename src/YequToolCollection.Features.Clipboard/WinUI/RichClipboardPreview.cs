using System.Net;
using System.Text.RegularExpressions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Windows.UI.Text;
using YequToolCollection.Features.Clipboard.Core;

namespace YequToolCollection.Features.Clipboard.WinUI;

internal static partial class RichClipboardPreview
{
    internal static RichTextBlock Create(ClipboardEntry item)
    {
        var document = new RichTextBlock { IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap };
        var paragraph = new Paragraph();
        document.Blocks.Add(paragraph);
        if (item.HtmlContent is { Length: > 0 and <= 500_000 } html)
        {
            int bold = 0, italic = 0, underline = 0;
            try
            {
                // Render local text and formatting only. No URI or embedded object reaches the WinUI tree.
                foreach (Match match in Tokens().Matches(RichClipboardFormats.SelectedHtml(html)))
                {
                    if (match.Groups["text"].Success)
                    {
                        AddText(WebUtility.HtmlDecode(match.Value));
                        continue;
                    }
                    int direction = match.Groups["close"].Success ? -1 : 1;
                    switch (match.Groups["tag"].Value.ToLowerInvariant())
                    {
                        case "b" or "strong": bold = Math.Max(0, bold + direction); break;
                        case "i" or "em": italic = Math.Max(0, italic + direction); break;
                        case "u": underline = Math.Max(0, underline + direction); break;
                        case "br": paragraph.Inlines.Add(new LineBreak()); break;
                        case "li": if (direction > 0) AddText("• "); else NewLine(); break;
                        case "p" or "div" or "tr" or "h1" or "h2" or "h3" or "blockquote":
                            if (direction < 0) NewLine();
                            break;
                        case "td" or "th": if (direction < 0) AddText("  "); break;
                    }
                }
            }
            catch (RegexMatchTimeoutException) { paragraph.Inlines.Clear(); }

            void AddText(string text)
            {
                var run = new Run { Text = text };
                if (bold > 0) run.FontWeight = Microsoft.UI.Text.FontWeights.Bold;
                if (italic > 0) run.FontStyle = FontStyle.Italic;
                if (underline > 0) run.TextDecorations = TextDecorations.Underline;
                paragraph.Inlines.Add(run);
            }

            void NewLine()
            {
                if (paragraph.Inlines.Count != 0) paragraph.Inlines.Add(new LineBreak());
            }
        }
        if (!paragraph.Inlines.OfType<Run>().Any(run => !string.IsNullOrWhiteSpace(run.Text)))
        {
            paragraph.Inlines.Clear();
            paragraph.Inlines.Add(new Run { Text = item.Content });
        }
        return document;
    }

    [GeneratedRegex(@"<!--[\s\S]*?(?:-->|$)|<(?<skip>script|style|head|iframe|object|template)\b[^>]*>[\s\S]*?(?:</\k<skip>\s*>|$)|<(?<close>/)?(?<tag>[a-z][\w:-]*)\b(?:[^>""']|""[^""]*""|'[^']*')*>|<![^>]*>|(?<text>[^<]+|<)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 250)]
    private static partial Regex Tokens();
}

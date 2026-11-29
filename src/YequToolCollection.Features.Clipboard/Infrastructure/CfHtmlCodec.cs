using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using YequToolCollection.Features.Clipboard.Core;

namespace YequToolCollection.Features.Clipboard.Infrastructure;

public static partial class CfHtmlCodec
{
    private const string StartMarker = "<!--StartFragment-->";
    private const string EndMarker = "<!--EndFragment-->";
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static string? Decode(ReadOnlySpan<byte> raw)
    {
        int nul = raw.IndexOf((byte)0);
        if (nul >= 0)
            raw = raw[..nul];
        if (raw.IsEmpty)
            return null;

        // Only examine the header for offsets. HTML itself can contain arbitrary field names.
        int markup = raw.IndexOf((byte)'<');
        int headerLength = markup >= 0 ? markup : Math.Min(raw.Length, 8192);
        var header = Encoding.UTF8.GetString(raw[..Math.Min(headerLength, 8192)]);
        int ReadOffset(string name)
        {
            var match = Regex.Match(header, @"(?:^|[\r\n])" + name + @":[ \t]*(-?\d+)", RegexOptions.IgnoreCase);
            return int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int offset)
                ? offset : -1;
        }

        int fragmentStart = ReadOffset("StartFragment");
        int fragmentEnd = ReadOffset("EndFragment");
        bool fragmentInBounds = fragmentStart >= 0 && fragmentEnd >= fragmentStart && fragmentEnd <= raw.Length;
        int start = ReadOffset("StartHTML");
        int end = ReadOffset("EndHTML");
        if (start < 0 || start > raw.Length)
            start = fragmentInBounds ? fragmentStart : markup >= 0 ? markup : 0;
        if (end < start || end > raw.Length)
            end = start == fragmentStart && fragmentInBounds ? fragmentEnd : raw.Length;

        try
        {
            var html = raw[start..end];
            string document = StrictUtf8.GetString(html);
            if (fragmentInBounds && fragmentStart >= start && fragmentEnd <= end)
            {
                try
                {
                    string before = WithoutFragmentMarkers(StrictUtf8.GetString(raw[start..fragmentStart]));
                    string fragment = WithoutFragmentMarkers(StrictUtf8.GetString(raw[fragmentStart..fragmentEnd]));
                    string after = WithoutFragmentMarkers(StrictUtf8.GetString(raw[fragmentEnd..end]));
                    document = before + StartMarker + fragment + EndMarker + after;
                }
                catch (DecoderFallbackException)
                {
                    // A producer may have counted UTF-16 units. Keep the existing HTML comments.
                }
            }

            // Some Tier producers append metadata after EndHTML.
            if (end < raw.Length)
            {
                string trailer = Encoding.UTF8.GetString(raw[end..]);
                foreach (Match marker in TierMarkers().Matches(trailer))
                    document += "\n" + marker.Value;
            }
            return document;
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    public static byte[] Encode(string html)
    {
        html = StripTierMarkers(html);
        var startMarker = FragmentStart().Match(html);
        var endMarker = startMarker.Success ? FragmentEnd().Match(html, startMarker.Index + startMarker.Length) : Match.Empty;
        int start, end;
        if (endMarker.Success)
        {
            start = startMarker.Index + startMarker.Length;
            end = endMarker.Index;
        }
        else
        {
            html = WithoutFragmentMarkers(html);
            // Legacy Tier entries can store a full document without boundary comments.
            var body = BodyStart().Match(html);
            var close = body.Success ? BodyEnd().Match(html, body.Index + body.Length) : Match.Empty;
            if (close.Success)
            {
                start = body.Index + body.Length;
                end = close.Index;
            }
            else
            {
                html = "<html><body>" + html + "</body></html>";
                start = "<html><body>".Length;
                end = html.Length - "</body></html>".Length;
            }
            html = html.Insert(end, EndMarker).Insert(start, StartMarker);
            start += StartMarker.Length;
            end += StartMarker.Length;
        }

        static string Header(int start, int end, int fragmentStart, int fragmentEnd) => FormattableString.Invariant(
            $"Version:1.0\r\nStartHTML:{start:D10}\r\nEndHTML:{end:D10}\r\nStartFragment:{fragmentStart:D10}\r\nEndFragment:{fragmentEnd:D10}\r\n");

        int headerBytes = Header(0, 0, 0, 0).Length;
        return Encoding.UTF8.GetBytes(Header(headerBytes, headerBytes + Encoding.UTF8.GetByteCount(html),
            headerBytes + Encoding.UTF8.GetByteCount(html.AsSpan(0, start)),
            headerBytes + Encoding.UTF8.GetByteCount(html.AsSpan(0, end))) + html + '\0');
    }

    public static string GetFragment(string html)
    {
        var start = FragmentStart().Match(html);
        if (!start.Success)
            return StripTierMarkers(html);
        int from = start.Index + start.Length;
        var end = FragmentEnd().Match(html, from);
        return StripTierMarkers(end.Success ? html[from..end.Index] : html);
    }

    public static string StripTierMarkers(string html) => TierMarkers().Replace(html, "");

    internal static string AppendToFragment(string html, string markup)
    {
        var start = FragmentStart().Match(html);
        var end = start.Success ? FragmentEnd().Match(html, start.Index + start.Length) : Match.Empty;
        if (!end.Success)
            end = BodyEnd().Match(html);
        return end.Success ? html.Insert(end.Index, markup) : html + markup;
    }

    private static string WithoutFragmentMarkers(string html) => FragmentEnd().Replace(FragmentStart().Replace(html, ""), "");

    [GeneratedRegex(@"<!--TIEZ_RICH_(?:FORMATS|IMAGE):[\s\S]*?-->", RegexOptions.CultureInvariant)]
    private static partial Regex TierMarkers();
    [GeneratedRegex(@"<!--\s*StartFragment\s*-->", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FragmentStart();
    [GeneratedRegex(@"<!--\s*EndFragment\s*-->", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FragmentEnd();
    [GeneratedRegex(@"<body\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BodyStart();
    [GeneratedRegex(@"</body\s*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BodyEnd();
}

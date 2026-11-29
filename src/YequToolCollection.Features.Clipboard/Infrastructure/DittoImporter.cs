using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Text;
using YequToolCollection.Features.Clipboard.Core;
using Microsoft.Data.Sqlite;

namespace YequToolCollection.Features.Clipboard.Infrastructure;

public sealed record DittoImportReport(int Scanned, int Imported, int Duplicates, int Unsupported, IReadOnlyList<string> Warnings);

public sealed class DittoImporter(TierStorage storage)
{
    private const int MaxFormat = ClipboardImages.MaximumBytes;
    private const double NoStickyOrder = -2147483647;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly UnicodeEncoding Utf16 = new(false, false, true);

    static DittoImporter() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public static IReadOnlyList<string> DiscoverPaths(params string[] additionalLocations)
    {
        string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        string? chocolatey = Environment.GetEnvironmentVariable("ChocolateyInstall");
        return DiscoverLocations(new[]
        {
            Under(roaming, "Ditto"), Under(local, "Ditto"), Under(local, "Ditto_WindowsApp"),
            Under(local, "Ditto_ChocolateyApp"), Under(programFiles, "Ditto"), Under(programFilesX86, "Ditto"),
            Under(chocolatey, Path.Combine("lib", "ditto", "tools"))
        }.OfType<string>().Concat(additionalLocations));

        static string? Under(string? root, string folder) => string.IsNullOrWhiteSpace(root) ? null : Path.Combine(root, folder);
    }

    internal static IReadOnlyList<string> DiscoverLocations(IEnumerable<string> locations)
    {
        var checkedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var matches = new List<(string Path, DateTime Modified)>();
        foreach (string location in locations)
        {
            try
            {
                string fullPath = Path.GetFullPath(location);
                var paths = Directory.Exists(fullPath) ? Directory.EnumerateFiles(fullPath) : [fullPath];
                foreach (string path in paths)
                {
                    if (Path.GetExtension(path).ToLowerInvariant() is not (".db" or ".db3" or ".dto") ||
                        !checkedPaths.Add(path) || !File.Exists(path))
                        continue;
                    try
                    {
                        using var db = TierStorage.OpenConnection(path, SqliteOpenMode.ReadOnly);
                        using var tx = db.BeginTransaction(deferred: true);
                        if (IsDitto(Columns(tx, "PRAGMA table_info('Main')"), Columns(tx, "PRAGMA table_info('Data')")))
                            matches.Add((path, File.GetLastWriteTimeUtc(path)));
                    }
                    catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException) { }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
        }
        return matches.OrderByDescending(item => item.Modified).ThenBy(item => item.Path, StringComparer.OrdinalIgnoreCase)
            .Select(item => item.Path).ToArray();
    }

    public Task<DittoImportReport> ImportAsync(string path, CancellationToken cancellationToken = default) =>
        storage.History.ImportDittoAsync(Read(Path.GetFullPath(path), cancellationToken), cancellationToken);

    internal sealed record Clip(IReadOnlyList<ClipboardEntry> Entries, IReadOnlyList<string> Warnings);

    private static IEnumerable<Clip> Read(string path, CancellationToken token)
    {
        using var db = TierStorage.OpenConnection(path, SqliteOpenMode.ReadOnly);
        using var tx = db.BeginTransaction(deferred: true);
        var main = Columns(tx, "PRAGMA table_info('Main')");
        var data = Columns(tx, "PRAGMA table_info('Data')");
        if (!IsDitto(main, data))
            throw new InvalidDataException("The selected file is not a supported Ditto database.");

        bool exported = main.Contains("lVersion") && data.Contains("lOriginalSize") && !main.Contains("lDate");
        string Expr(string key, string fallback = "0") => main.Contains(key) ? $"COALESCE({key}, {fallback})" : fallback;
        string parent = Expr("lParentID", "-1");
        string group = Expr("bIsGroup");
        var groups = tx.Read($"SELECT lID, COALESCE(mText, ''), {parent} FROM Main WHERE {group} <> 0",
            row => (Id: row.GetInt64(0), Name: row.GetString(1).Trim(), Parent: row.GetInt64(2)))
            .ToDictionary(row => row.Id);
        long max = (long)tx.Scalar("SELECT COALESCE(MAX(lID), 0) FROM Main")!;
        long fallback = new DateTimeOffset(File.GetLastWriteTimeUtc(path)).ToUnixTimeMilliseconds();
        const string sentinel = "-2147483647";
        using var cmd = tx.Command($"""
            SELECT lID, {Expr("lDate")}, COALESCE(mText, ''), {Expr("lDontAutoDelete")}, {parent},
                {Expr("stickyClipOrder", sentinel)}, {Expr("stickyClipGroupOrder", sentinel)}, {Expr("QuickPasteText", "''")},
                {Expr("lShortCut")}, {Expr("globalShortCut")}, {Expr("lastPasteDate")}, {Expr("MoveToGroupShortCut")},
                {Expr("GlobalMoveToGroupShortCut")}
            FROM Main WHERE lID > 0 AND {group} = 0 ORDER BY lID
            """);
        using var rows = cmd.ExecuteReader();
        while (rows.Read())
        {
            token.ThrowIfCancellationRequested();
            long id = rows.GetInt64(0), parentId = rows.GetInt64(4);
            long time = Time(rows.GetInt64(1), Math.Max(1, fallback - (max - id)));
            double groupOrder = rows.GetDouble(6);
            double order = parentId > 0 && Sticky(groupOrder) ? groupOrder : rows.GetDouble(5);
            bool pinned = rows.GetInt64(3) != 0 || Sticky(order);
            var item = new ClipboardEntry
            {
                CreatedAt = time, Timestamp = time, SortAt = time, SourceApp = "Ditto",
                IsPinned = pinned, PinnedOrder = pinned ? Sticky(order) ? Scale(order) : time : 0,
                Tags = GroupTag(parentId), Note = rows.GetString(7).Trim(),
                ItemHotkey = Hotkey(rows.GetInt64(8)), ItemHotkeyGlobal = rows.GetInt64(9) != 0,
                LastUsedAt = Time(rows.GetInt64(10), 0), MoveToGroupHotkey = Hotkey(rows.GetInt64(11)),
                MoveToGroupHotkeyGlobal = rows.GetInt64(12) != 0
            };
            var warnings = new HashSet<string>(StringComparer.Ordinal);
            var formats = ReadFormats(tx, id, data, exported, warnings, token);
            var entries = BuildEntries(item, rows.GetString(2), formats, warnings);
            yield return new(entries, warnings.ToArray());
        }
        yield break;

        string[] GroupTag(long id)
        {
            var names = new List<string>();
            var seen = new HashSet<long>();
            while (id > 0 && seen.Add(id))
            {
                if (!groups.TryGetValue(id, out var row))
                    return [];
                if (row.Name.Length > 0)
                    names.Add(row.Name);
                id = row.Parent;
            }
            names.Reverse();
            return names.Count == 0 ? [] : ["Ditto · " + string.Join(" / ", names)];
        }
    }

    private static HashSet<string> Columns(SqliteTransaction tx, string pragma) =>
        tx.Read(pragma, row => row.GetString(1)).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static bool IsDitto(HashSet<string> main, HashSet<string> data) =>
        main.IsSupersetOf(["lID", "mText"]) && data.IsSupersetOf(["lParentID", "strClipBoardFormat", "ooData"]);

    private static Dictionary<string, byte[]> ReadFormats(SqliteTransaction tx, long id, HashSet<string> columns,
        bool exported, HashSet<string> warnings, CancellationToken token)
    {
        string size = exported ? "COALESCE(lOriginalSize, 0)" : "0";
        string order = columns.Contains("lID") ? " ORDER BY lID DESC" : "";
        using var cmd = tx.Command($"""
            SELECT COALESCE(strClipBoardFormat, ''),
                CASE WHEN length(ooData) <= $limit THEN ooData ELSE NULL END, {size}, COALESCE(length(ooData),0)
            FROM Data WHERE lParentID=$id{order}
            """, ("$id", id), ("$limit", MaxFormat));
        using var rows = cmd.ExecuteReader();
        var formats = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        while (rows.Read())
        {
            token.ThrowIfCancellationRequested();
            if (rows.IsDBNull(1))
            {
                if (rows.GetInt64(3) > MaxFormat)
                    warnings.Add("Skipped a Ditto format larger than 64 MiB.");
                continue;
            }
            string name = rows.GetString(0).Trim();
            if (name.Length == 0 || formats.ContainsKey(name))
                continue;
            if (formats.Count >= 256 || total >= 2L * MaxFormat)
            {
                warnings.Add("Skipped excess Ditto formats for one entry.");
                break;
            }
            byte[] bytes = rows.GetFieldValue<byte[]>(1);
            if (exported)
            {
                try { bytes = Decompress(bytes, rows.GetInt64(2)); }
                catch (InvalidDataException)
                {
                    warnings.Add("Skipped a damaged compressed Ditto format.");
                    continue;
                }
            }
            if (bytes.Length > 0)
            {
                total += bytes.Length;
                formats.Add(name, bytes);
            }
        }
        return formats;
    }

    private static byte[] Decompress(byte[] bytes, long size)
    {
        if (size is <= 0 or > MaxFormat)
            throw new InvalidDataException("Invalid Ditto export size.");
        using var data = new MemoryStream(bytes, writable: false);
        using var decoder = new ZLibStream(data, CompressionMode.Decompress);
        using var output = new MemoryStream((int)Math.Min(size, 256 * 1024));
        byte[] buffer = new byte[64 * 1024];
        int read;
        while ((read = decoder.Read(buffer)) != 0)
        {
            if (output.Length + read > MaxFormat)
                throw new InvalidDataException("Oversized Ditto export data.");
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }

    private static ClipboardEntry[] BuildEntries(ClipboardEntry template, string description, Dictionary<string, byte[]> formats,
        HashSet<string> warnings)
    {
        uint lcid = formats.GetValueOrDefault("cf_locale") is { Length: >= 4 } locale ?
            BinaryPrimitives.ReadUInt32LittleEndian(locale) : 0;
        if (formats.GetValueOrDefault("cf_hdrop") is { } drop &&
            ReadDropFiles(drop, lcid) is { Length: > 0 } files)
        {
            return files.Select((path, index) =>
            {
                var type = Path.GetExtension(path).ToLowerInvariant() is ".mp4" or ".mov" or ".avi" or ".mkv" or ".webm" or ".m4v"
                    ? ClipboardContentType.Video : ClipboardContentType.File;
                long sort = template.SortAt + Math.Min(long.MaxValue - template.SortAt, index);
                return template with { ContentType = type, Content = path, SortAt = sort, Timestamp = sort, IsExternal = true };
            }).ToArray();
        }

        string? text = DecodeUnicode(formats.GetValueOrDefault("cf_unicodetext")) ??
            DecodeLegacy(formats.GetValueOrDefault("utf8_string") ?? formats.GetValueOrDefault("text/plain;charset=utf-8"), 0) ??
            DecodeLegacy(formats.GetValueOrDefault("cf_text") ?? formats.GetValueOrDefault("cf_oemtext"), lcid);
        var named = NamedFormats(formats, warnings);
        if (formats.GetValueOrDefault("html format") is { } htmlBytes &&
            CfHtmlCodec.Decode(htmlBytes) is { } html && !string.IsNullOrWhiteSpace(html))
        {
            string content = string.IsNullOrWhiteSpace(text) ? ContentPolicy.HtmlText(html) : text;
            if (content.Length != 0)
                return [Rich(content, html)];
        }
        if (text is { Length: > 0 })
            return named.Count == 0 ? [template with { ContentType = ContentPolicy.ClassifyText(text), Content = text }] : [Rich(text)];
        if (named.Count != 0)
        {
            string content = description.Trim();
            if (content.Length == 0 && formats.GetValueOrDefault("rich text format") is { } rtf)
                content = ReadRtf(rtf) ?? "";
            if (content.Length == 0)
                content = $"Ditto 原始剪贴板数据（{string.Join(", ", formats.Keys.Take(4))}）";
            return [Rich(content)];
        }

        foreach (string key in new[] { "png", "image/png", "cf_dibv5", "cf_dib" })
        {
            if (!formats.TryGetValue(key, out var bits))
                continue;
            byte[]? png = key.StartsWith("cf_", StringComparison.Ordinal) ? Win32ClipboardCodecs.DibToPng(bits) :
                Win32ClipboardCodecs.ValidEncodedDimensions(bits, "png") ? bits : null;
            if (png is not null)
                return [template with { ContentType = ClipboardContentType.Image, Content = "data:image/png;base64," + Convert.ToBase64String(png) }];
        }
        return [];

        ClipboardEntry Rich(string content, string? html = null) => template with
        {
            ContentType = ClipboardContentType.RichText, Content = content,
            HtmlContent = RichClipboardFormats.Pack(html ?? $"<pre style=\"white-space: pre-wrap\">{WebUtility.HtmlEncode(content)}</pre>", named)
        };
    }

    private static List<ClipboardFormat> NamedFormats(Dictionary<string, byte[]> formats, HashSet<string> warnings)
    {
        var result = new List<ClipboardFormat>();
        int bytesTotal = 0;
        foreach (var (original, bytes) in formats)
        {
            string name = original.ToLowerInvariant();
            string? alias = name switch
            {
                "rich text format" => "Rich Text Format",
                "cf_sylk" => RichClipboardFormats.WindowsStandardFormatPrefix + "4",
                "cf_dif" => RichClipboardFormats.WindowsStandardFormatPrefix + "5",
                "cf_tiff" => RichClipboardFormats.WindowsStandardFormatPrefix + "6",
                "cf_pendata" => RichClipboardFormats.WindowsStandardFormatPrefix + "10",
                "cf_riff" => RichClipboardFormats.WindowsStandardFormatPrefix + "11",
                "cf_wave" => RichClipboardFormats.WindowsStandardFormatPrefix + "12",
                "html format" or "png" or "image/png" or "image/jpeg" or "image/gif" or "image/bmp" => null,
                _ => name.StartsWith("cf_", StringComparison.Ordinal) ? null : original
            };
            if (name is "cf_bitmap" or "cf_metafilepict" or "cf_palette" or "cf_enhmetafile")
                warnings.Add("Skipped a Ditto format that requires a live Windows GDI handle.");
            if (alias is null)
                continue;
            if (result.Count >= 32 || bytes.Length > 8 * 1024 * 1024 || bytesTotal + bytes.Length > 24 * 1024 * 1024)
            {
                warnings.Add("Skipped a custom Ditto format outside the import limits.");
                continue;
            }
            bytesTotal += bytes.Length;
            result.Add(new(alias, bytes));
        }
        return result;
    }

    private static string? ReadRtf(byte[] rtf)
    {
        string? text = null;
        var worker = new Thread(() => text = Win32ClipboardCodecs.ReadRtfText(rtf)?.Trim()) { IsBackground = true };
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
        worker.Join();
        return text;
    }

    private static string? DecodeUnicode(byte[]? bytes)
    {
        if (bytes is null)
            return null;
        try { return Utf16.GetString(bytes.AsSpan(0, bytes.Length & ~1)).TrimStart('\ufeff').TrimEnd('\0'); }
        catch (DecoderFallbackException) { return null; }
    }

    private static string? DecodeLegacy(ReadOnlySpan<byte> bytes, uint lcid)
    {
        int end = bytes.IndexOf((byte)0);
        if (end >= 0)
            bytes = bytes[..end];
        if (bytes.IsEmpty)
            return null;
        try { return Utf8.GetString(bytes); }
        catch (DecoderFallbackException)
        {
            int page = (lcid & 0x3ff) switch
            {
                4 => lcid is 0x0404 or 0x0c04 or 0x1404 ? 950 : 936,
                0x11 => 932, 0x12 => 949, _ => 1252
            };
            return Encoding.GetEncoding(page).GetString(bytes);
        }
    }

    private static string[] ReadDropFiles(byte[] bytes, uint lcid)
    {
        if (bytes.Length < 20)
            return [];
        uint offset = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
        if (offset < 20 || offset >= bytes.Length)
            return [];
        bool wide = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(16)) != 0;
        ReadOnlySpan<byte> data = bytes.AsSpan((int)offset);
        var paths = new List<string>();
        int step = wide ? 2 : 1;
        while (data.Length >= step && paths.Count < 4096)
        {
            int end = 0;
            while (end + step <= data.Length && (data[end] != 0 || wide && data[end + 1] != 0))
                end += step;
            if (end == 0 || end + step > data.Length)
                break;
            string? path = wide ? DecodeUnicode(data[..end].ToArray()) : DecodeLegacy(data[..end], lcid);
            if (!string.IsNullOrWhiteSpace(path))
                paths.Add(path);
            data = data[(end + step)..];
        }
        return paths.ToArray();
    }

    private static bool Sticky(double order) => double.IsFinite(order) && Math.Abs(order - NoStickyOrder) > double.Epsilon;
    private static long Scale(double order) => (long)Math.Clamp(Math.Round(order * 1_000_000, MidpointRounding.AwayFromZero),
        long.MinValue, Math.BitDecrement((double)long.MaxValue));
    private static long Time(long value, long fallback) => value <= 0 ? fallback : value < 10_000_000_000L ? value * 1000 : value;

    private static string Hotkey(long value)
    {
        if (value <= 0)
            return "";
        var parts = new List<string>();
        if ((value & 0x200) != 0) parts.Add("Ctrl");
        if ((value & 0x100) != 0) parts.Add("Shift");
        if ((value & 0x400) != 0) parts.Add("Alt");
        int key = (byte)value;
        parts.Add(key switch
        {
            >= '0' and <= '9' or >= 'A' and <= 'Z' => ((char)key).ToString(),
            >= 0x70 and <= 0x87 => $"F{key - 0x6f}",
            8 => "Backspace", 9 => "Tab", 13 => "Enter", 27 => "Esc", 32 => "Space",
            33 => "PageUp", 34 => "PageDown", 35 => "End", 36 => "Home", 37 => "Left",
            38 => "Up", 39 => "Right", 40 => "Down", 46 => "Delete", _ => $"VK_{key:X2}"
        });
        return string.Join('+', parts);
    }
}

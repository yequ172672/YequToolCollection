using System.Text.Json;
using System.Text.Json.Serialization;

namespace YequToolCollection.Features.Clipboard.Core;

[JsonConverter(typeof(JsonStringEnumConverter<ClipboardContentType>))]
public enum ClipboardContentType
{
    [JsonStringEnumMemberName("text")] Text,
    [JsonStringEnumMemberName("url")] Url,
    [JsonStringEnumMemberName("code")] Code,
    [JsonStringEnumMemberName("rich_text")] RichText,
    [JsonStringEnumMemberName("image")] Image,
    [JsonStringEnumMemberName("file")] File,
    [JsonStringEnumMemberName("video")] Video
}

public static class ClipboardContentTypes
{
    public static string ToStorage(this ClipboardContentType type) => type switch
    {
        ClipboardContentType.Text => "text",
        ClipboardContentType.Url => "url",
        ClipboardContentType.Code => "code",
        ClipboardContentType.RichText => "rich_text",
        ClipboardContentType.Image => "image",
        ClipboardContentType.File => "file",
        ClipboardContentType.Video => "video",
        _ => throw new ArgumentOutOfRangeException(nameof(type))
    };

    public static ClipboardContentType? FromStorage(string type) => type switch
    {
        "text" => ClipboardContentType.Text,
        "url" => ClipboardContentType.Url,
        "code" => ClipboardContentType.Code,
        "rich_text" => ClipboardContentType.RichText,
        "image" => ClipboardContentType.Image,
        "file" => ClipboardContentType.File,
        "video" => ClipboardContentType.Video,
        _ => null
    };

    public static bool IsText(this ClipboardContentType type) =>
        type is ClipboardContentType.Text or ClipboardContentType.Url or ClipboardContentType.Code or ClipboardContentType.RichText;
}

public sealed record ClipboardEntry
{
    public long Id { get; init; }
    public ClipboardContentType ContentType { get; init; }
    public string Content { get; init; } = "";
    public string Preview { get; init; } = "";
    public string? HtmlContent { get; init; }
    public string SourceApp { get; init; } = "";
    public string? SourceAppPath { get; init; }
    public long Timestamp { get; init; }
    public long CreatedAt { get; init; }
    public long SortAt { get; init; }
    public long LastUsedAt { get; init; }
    public long TagsUpdatedAt { get; init; }
    public bool IsPinned { get; init; }
    public long PinnedOrder { get; init; }
    public bool IsExternal { get; init; }
    public bool FilePreviewExists { get; init; } = true;
    public bool IsUnavailable { get; init; }
    public IReadOnlyList<string> Tags { get; init; } = [];
    public string Note { get; init; } = "";
    public long UseCount { get; init; }
    public long ContentHash { get; init; }
    public string ItemHotkey { get; init; } = "";
    public bool ItemHotkeyGlobal { get; init; }
    public string MoveToGroupHotkey { get; init; } = "";
    public bool MoveToGroupHotkeyGlobal { get; init; }
}

public enum HistorySort { Activity, Created, LastUsed, Usage, Manual, Recent }
public sealed record HistoryQuery(
    string Search = "", ClipboardContentType? ContentType = null,
    string? Tag = null, int PageSize = 50, HistorySort Sort = HistorySort.Activity,
    HistoryCursor? After = null, bool IncludePayload = false, bool PinsFirst = true);
public sealed record HistoryCursor(long Pinned, long PinOrder, long SortValue, long SortAt, long Id, int Rank = 0, int Returned = 0);
public sealed record HistoryPage(IReadOnlyList<ClipboardEntry> Entries, HistoryCursor? Next, IReadOnlyList<long> UnavailableIds);
public sealed record HistoryClearFilter(ClipboardContentType? ContentType = null, string? Tag = null,
    long? CreatedAtOrBefore = null, bool PreserveNotes = false);
public sealed record SavedTag(string Name, string? Color = null);
public sealed record TagUsage(string Name, string? Color, long Count);
public enum ItemShortcutAction { Paste, MoveToGroup }
public sealed record ItemShortcut(long ItemId, string Chord, bool Global, ItemShortcutAction Action, string? Group = null);
public sealed record PerAppPolicy
{
    [JsonPropertyName("id")] public string Id { get; init; } = "";
    [JsonPropertyName("enabled")] public bool Enabled { get; init; } = true;
    [JsonPropertyName("appName")] public string AppName { get; init; } = "";
    [JsonPropertyName("appPath")] public string AppPath { get; init; } = "";
    [JsonPropertyName("action")] public string Action { get; init; } = "clean";
    [JsonPropertyName("contentTypes")] public IReadOnlyList<ClipboardContentType> ContentTypes { get; init; } =
        Array.AsReadOnly(Enum.GetValues<ClipboardContentType>());
    [JsonPropertyName("cleanupRules")] public string CleanupRules { get; init; } = "";
    [JsonExtensionData] public Dictionary<string, JsonElement>? ExtensionData { get; init; }
}

public sealed record PasteTarget(nint RootWindow, nint FocusedWindow, int ProcessId, string? ExecutablePath = null)
{
    internal ClipboardForeground? FrozenTarget { get; init; }
}

internal readonly record struct ClipboardForeground(nint Handle, uint ProcessId, Guid EditorId = default);

[JsonConverter(typeof(JsonStringEnumConverter<PasteMethod>))]
public enum PasteMethod
{
    [JsonStringEnumMemberName("auto")] Auto,
    [JsonStringEnumMemberName("ctrl_v")] CtrlV,
    [JsonStringEnumMemberName("ctrl_shift_v")] CtrlShiftV,
    [JsonStringEnumMemberName("shift_insert")] ShiftInsert,
    [JsonStringEnumMemberName("game_mode")] GameMode
}
public sealed record ClipboardFormat(string Name, ReadOnlyMemory<byte> Bytes);
public sealed record ClipboardChange(uint Sequence, string SourceApp = "", string? SourceAppPath = null,
    bool IsSelfWrite = false, int SourceProcessId = 0);
public sealed record ClipboardSnapshot(
    uint Sequence, string Text = "", string? Html = null,
    IReadOnlyList<string>? Files = null, ReadOnlyMemory<byte> Image = default,
    IReadOnlyList<ClipboardFormat>? Formats = null, string SourceApp = "", string? SourceAppPath = null)
{
    internal int SourceProcessId { get; init; }
}

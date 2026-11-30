using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using YequToolCollection.Features.Yanzi.Commands;

namespace YequToolCollection.Features.Yanzi.Extensions;

public sealed record LocalExtensionManifest
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly Regex ValidId = new(@"\A[a-zA-Z0-9_-]{1,128}\z", RegexOptions.CultureInvariant);
    private static readonly Regex DeviceName = new(
        @"\A(?:con|prn|aux|nul|com[0-9¹²³]|lpt[0-9¹²³])\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string? Version { get; init; }
    public string? Category { get; init; }
    public string? Description { get; init; }
    public string? Icon { get; init; }
    public string[] Keywords { get; init; } = [];
    public string? OpenTarget { get; init; }
    public string[] QueryPrefixes { get; init; } = [];
    public string? QueryTargetTemplate { get; init; }
    public string? Runtime { get; init; }
    public string? EntryMode { get; init; }
    public string? EntryPoint { get; init; }
    public ScriptDefinition? Script { get; init; }
    public bool Enabled { get; init; } = true;
    public string[] Permissions { get; init; } = [];

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? AdditionalProperties { get; init; }

    public sealed record ScriptDefinition(string Source);

    [JsonIgnore]
    public string? ScriptLanguage => Runtime?.Trim().ToLowerInvariant() switch
    {
        "cs" or "c#" or "csharp" => "csharp",
        "ps1" or "powershell" => "powershell",
        _ => null
    };

    [JsonIgnore]
    public bool IsInline => string.Equals(EntryMode, "inline", StringComparison.OrdinalIgnoreCase)
        || (string.IsNullOrWhiteSpace(EntryMode) && Script is not null);

    public static LocalExtensionManifest Parse(string json)
    {
        var trimmed = json.Trim().TrimStart('\uFEFF').TrimStart();
        if (trimmed.StartsWith("```", StringComparison.Ordinal) && trimmed.EndsWith("```", StringComparison.Ordinal))
        {
            var start = trimmed.IndexOf('\n');
            if (start >= 0 && start < trimmed.Length - 3)
                trimmed = trimmed[(start + 1)..^3];
        }

        var manifest = JsonSerializer.Deserialize<LocalExtensionManifest>(trimmed, Json)
            ?? throw new InvalidDataException("A manifest object is required.");
        return manifest.Validate();
    }

    public CommandDescriptor ToCommand() => new(Id, Name)
    {
        Description = Description,
        Category = Category,
        Keywords = Keywords,
        OpenTarget = OpenTarget,
        QueryPrefixes = QueryPrefixes,
        QueryTargetTemplate = QueryTargetTemplate
    };

    internal static bool IsValidId(string? id) => id is not null && ValidId.IsMatch(id) && !DeviceName.IsMatch(id);

    internal static bool IsSafeSegment(string segment) =>
        segment.Length > 0 && !segment.EndsWith('.') && !segment.EndsWith(' ') &&
        segment.IndexOfAny(['<', '>', ':', '"', '|', '?', '*']) < 0 &&
        !segment.Any(char.IsControl) && !DeviceName.IsMatch(segment.Split('.')[0].TrimEnd());

    internal LocalExtensionManifest Validate()
    {
        if (!IsValidId(Id) || string.IsNullOrWhiteSpace(Name))
            throw new InvalidDataException("The manifest needs a safe extension ID and a name.");

        if (!string.IsNullOrWhiteSpace(Runtime))
        {
            if (ScriptLanguage is null)
                throw new InvalidDataException($"Unsupported script runtime '{Runtime}'.");
            if (IsInline ? string.IsNullOrWhiteSpace(Script?.Source) : string.IsNullOrWhiteSpace(EntryPoint))
                throw new InvalidDataException("The script needs an inline source or an entry point.");
        }

        if (EntryPoint is not null)
            ProfilePaths.ValidateRelativePath(EntryPoint);

        if (QueryTargetTemplate is { } template &&
            (!template.Contains("{query}", StringComparison.Ordinal) ||
             !Uri.TryCreate(template.Replace("{query}", "example", StringComparison.Ordinal), UriKind.Absolute, out var uri) ||
             uri.Scheme is not ("http" or "https") || uri.UserInfo.Length > 0 ||
             !Uri.TryCreate(template.Replace("{query}", "other", StringComparison.Ordinal), UriKind.Absolute, out var alternative) ||
             !string.Equals(uri.Authority, alternative.Authority, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("A query target must be an HTTP(S) URL with {query} in the path, query or fragment.");

        if (ScriptLanguage is null && string.IsNullOrWhiteSpace(OpenTarget) && QueryTargetTemplate is null)
            throw new InvalidDataException("The extension needs an open target, query target or script.");

        return this with
        {
            Name = Name.Trim(),
            Keywords = Clean(Keywords),
            QueryPrefixes = Clean(QueryPrefixes),
            Permissions = Clean(Permissions)
        };
    }

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    private static string[] Clean(string[]? values) => (values ?? [])
        .Where(value => !string.IsNullOrWhiteSpace(value)).Select(value => value.Trim())
        .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
}

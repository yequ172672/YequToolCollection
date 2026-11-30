namespace YequToolCollection.Features.Yanzi.Commands;

public enum CommandKind { Extension, Application, File }

public sealed record CommandDescriptor(string Id, string Title, CommandKind Kind = CommandKind.Extension)
{
    public string? Description { get; init; }
    public string? Category { get; init; }
    public string? OpenTarget { get; init; }
    public IReadOnlyList<string> Keywords { get; init; } = [];
    public IReadOnlyList<string> QueryPrefixes { get; init; } = [];
    public string? QueryTargetTemplate { get; init; }
}

public sealed record SearchResult(CommandDescriptor Command, int Score, string? Argument = null)
{
    internal string? MatchedPrefix { get; init; }

    public string? ResolveTarget() => Argument is { Length: > 0 } && Command.QueryTargetTemplate is { } template
        ? template.Replace("{query}", Uri.EscapeDataString(Argument), StringComparison.Ordinal)
        : Command.OpenTarget;
}

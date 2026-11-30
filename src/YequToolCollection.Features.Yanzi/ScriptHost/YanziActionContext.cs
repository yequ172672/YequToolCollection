public sealed class YanziActionContext
{
    public required string ExtensionId { get; init; }
    public required string ExtensionDirectory { get; init; }
    public required string InputText { get; init; }
    public required string LaunchSource { get; init; }
    public IReadOnlyList<string> SelectedFiles { get; init; } = [];
}

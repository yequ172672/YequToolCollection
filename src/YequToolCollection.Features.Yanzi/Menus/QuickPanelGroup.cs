namespace YequToolCollection.Features.Yanzi.Menus;

public sealed record QuickPanelGroup
{
    public const int Columns = 4;
    public const int Rows = 3;
    public const int SlotCount = Columns * Rows;

    public string Id { get; init; } = "default";
    public string Name { get; init; } = "Quick panel";
    public string? ContextProcessName { get; init; }
    public List<string?> Slots { get; init; } = [];
    public List<QuickPanelSlot?> SlotItems { get; init; } = [];

    public QuickPanelGroup Normalize()
    {
        var items = Enumerable.Range(0, SlotCount)
            .Select(index => SlotItems is { Count: > 0 }
                ? QuickPanelSlot.Normalize(SlotItems.ElementAtOrDefault(index))
                : QuickPanelSlot.FromLegacy(Slots?.ElementAtOrDefault(index)))
            .ToList();

        return this with
        {
            SlotItems = items,
            Slots = items.Select(item => item is { IsFolder: false } ? item.ExtensionId : null).ToList()
        };
    }
}

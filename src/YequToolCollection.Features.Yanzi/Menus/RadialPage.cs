namespace YequToolCollection.Features.Yanzi.Menus;

public sealed record RadialPage
{
    public string Id { get; init; } = "default";
    public string Name { get; init; } = "Radial menu";
    public string? ContextProcessName { get; init; }
    public List<string?> Slots { get; init; } = [];
    public List<string?> SlotTitles { get; init; } = [];
    public List<string?> ChildPageIds { get; init; } = [];

    public RadialPage Normalize() => this with
    {
        Slots = NormalizeSlots(Slots),
        SlotTitles = NormalizeSlots(SlotTitles),
        ChildPageIds = NormalizeSlots(ChildPageIds)
    };

    private static List<string?> NormalizeSlots(IReadOnlyList<string?>? slots) =>
        Enumerable.Range(0, RadialLayout.SlotCount)
            .Select(index => slots?.ElementAtOrDefault(index)?.Trim()).ToList();
}

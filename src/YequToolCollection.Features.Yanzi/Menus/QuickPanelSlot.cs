using System.Text.Json.Serialization;

namespace YequToolCollection.Features.Yanzi.Menus;

public sealed record QuickPanelSlot
{
    public const int FolderSlotCount = 24;
    public string ItemType { get; init; } = "extension";
    public string? ExtensionId { get; init; }
    public string? FolderName { get; init; }
    public List<string?> FolderExtensionIds { get; init; } = [];
    public List<QuickPanelSlot?> FolderSlotItems { get; init; } = [];
    [JsonIgnore]
    public bool IsFolder => string.Equals(ItemType, "folder", StringComparison.OrdinalIgnoreCase);

    internal static QuickPanelSlot? FromLegacy(string? id) =>
        string.IsNullOrWhiteSpace(id) ? null : new() { ExtensionId = id.Trim() };

    internal static QuickPanelSlot? Normalize(QuickPanelSlot? slot)
    {
        if (slot is null)
            return null;

        if (!slot.IsFolder)
            return FromLegacy(slot.ExtensionId);

        var children = slot.FolderSlotItems is { Count: > 0 }
            ? slot.FolderSlotItems.Take(FolderSlotCount).Select(Normalize).ToList()
            : (slot.FolderExtensionIds ?? []).Select(FromLegacy).OfType<QuickPanelSlot>()
                .DistinctBy(child => child.ExtensionId, StringComparer.OrdinalIgnoreCase)
                .Take(FolderSlotCount).Cast<QuickPanelSlot?>().ToList();
        while (children.Count < FolderSlotCount)
            children.Add(null);

        return children.Any(child => child is not null)
            ? slot with
            {
                ItemType = "folder",
                FolderName = string.IsNullOrWhiteSpace(slot.FolderName) ? "Folder" : slot.FolderName.Trim(),
                FolderSlotItems = children,
                FolderExtensionIds = children.Select(child => child?.ExtensionId)
                    .Where(id => id is not null).ToList()
            }
            : null;
    }
}

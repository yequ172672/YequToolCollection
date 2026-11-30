namespace YequToolCollection.Contracts.Ipc;

public sealed record TrayItem(string Label, Activation? Activation = null, ModulePause? Pause = null,
    bool Enabled = true, bool Checked = false);
public sealed record TrayLabels(string Settings, string About, string Exit);
public sealed record TrayConfiguration(IReadOnlyList<TrayItem> Items, string? ToolTip = null,
    TrayLabels? Labels = null);

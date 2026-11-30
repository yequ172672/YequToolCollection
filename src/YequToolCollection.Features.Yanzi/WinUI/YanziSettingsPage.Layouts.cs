using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using YequToolCollection.Features.Yanzi.Menus;

namespace YequToolCollection.Features.Yanzi.WinUI;

public sealed partial class YanziSettingsPage
{
    private readonly Stack<(List<QuickPanelSlot?> Slots, int ParentIndex)> folderSlots = new();
    private enum LayoutKind { Radial, Global, Context }
    private enum AssignmentKind { Empty, Extension, Page, Folder, NewFolder }
    private sealed record Assignment(AssignmentKind Kind, string? Id, string Title);

    private sealed class LayoutChoice(LayoutKind kind, string id, string name) : INotifyPropertyChanged
    {
        public LayoutKind Kind => kind;
        public string Id => id;
        public string Name { get; private set; } = name;
        public event PropertyChangedEventHandler? PropertyChanged;
        internal void Rename(string caption)
        {
            Name = caption;
            PropertyChanged?.Invoke(this, new(nameof(Name)));
        }
    }

    private LayoutChoice? SelectedLayout => Layouts.SelectedItem as LayoutChoice;
    private RadialPage SelectedPage => draft.RadialPages.First(page => page.Id == SelectedLayout!.Id);
    private List<QuickPanelGroup> Groups(LayoutKind kind) =>
        kind == LayoutKind.Global ? draft.QuickPanelGlobalGroups : draft.QuickPanelContextGroups;
    private QuickPanelGroup SelectedGroup => Groups(SelectedLayout!.Kind).First(group => group.Id == SelectedLayout.Id);
    private List<QuickPanelSlot?> PanelSlots => folderSlots.TryPeek(out var folder) ? folder.Slots : SelectedGroup.SlotItems;

    private void LocalizeLayouts()
    {
        LayoutHeading.Text = text.Text("Layouts");
        Layouts.Header = text.Text("Layout");
        AddLayout.Content = text.Text("AddLayout");
        AddRadial.Text = text.Text("RadialPage");
        AddGlobal.Text = text.Text("GlobalGroup");
        AddContext.Text = text.Text("ContextGroup");
        RemoveLayout.Content = text.Text("RemoveLayout");
        LayoutName.Header = text.Text("LayoutName");
        ContextProcess.Header = text.Text("LayoutProcess");
        BackFolder.Content = text.Text("Back");
        SlotIndex.Header = text.Text("Slot");
        AssignedAction.Header = text.Text("Action");
        EditFolder.Content = text.Text("OpenFolder");
        if (SelectedLayout is { } layout)
        {
            RefreshLayouts(layout.Kind, layout.Id, reloadFields: false);
            LayoutName.PlaceholderText = text.Text(layout.Kind == LayoutKind.Radial ? "Radial" : "Panel");
            RefreshSlots(SlotIndex.SelectedIndex);
        }
    }

    private void RefreshLayouts(LayoutKind kind, string? id, bool reloadFields = true)
    {
        var choices = draft.RadialPages.Select(page => NewChoice(LayoutKind.Radial, page.Id, text.RadialName(page)))
            .Concat(draft.QuickPanelGlobalGroups.Select(group => NewChoice(LayoutKind.Global, group.Id, text.GroupName(group))))
            .Concat(draft.QuickPanelContextGroups.Select(group => NewChoice(LayoutKind.Context, group.Id, text.GroupName(group))))
            .ToArray();

        updating = true;
        Layouts.ItemsSource = choices;
        Layouts.SelectedItem = choices.FirstOrDefault(choice => choice.Kind == kind && choice.Id == id)
            ?? choices.FirstOrDefault(choice => choice.Kind == kind) ?? choices[0];
        updating = false;
        if (reloadFields)
            LoadLayoutFields();
        RefreshLayoutActions();
    }

    private LayoutChoice NewChoice(LayoutKind kind, string id, string name) =>
        new(kind, id, text.Text("LayoutChoice", name, KindName(kind)));

    private string KindName(LayoutKind kind) => text.Text(kind switch
    {
        LayoutKind.Radial => "RadialPage",
        LayoutKind.Global => "GlobalGroup",
        _ => "ContextGroup"
    });

    private void LayoutChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!updating && SelectedLayout is not null)
        {
            LoadLayoutFields();
            RefreshLayoutActions();
        }
    }

    private void LoadLayoutFields()
    {
        if (SelectedLayout is not { } layout)
            return;
        updating = true;
        folderSlots.Clear();
        var radial = layout.Kind == LayoutKind.Radial;
        var name = radial ? SelectedPage.Name : SelectedGroup.Name;
        LayoutName.Text = (radial ? name == "Radial menu" : name == "Quick panel") ? "" : name;
        LayoutName.PlaceholderText = text.Text(radial ? "Radial" : "Panel");
        ContextProcess.Visibility = layout.Kind == LayoutKind.Global ? Visibility.Collapsed : Visibility.Visible;
        ContextProcess.Text = (radial ? SelectedPage.ContextProcessName : SelectedGroup.ContextProcessName) ?? "";
        updating = false;
        RefreshSlots(0);
    }

    private void RefreshLayoutActions()
    {
        if (SelectedLayout is not { } layout)
            return;
        var selectedId = layout.Kind switch
        {
            LayoutKind.Radial => draft.SelectedRadialPageId,
            LayoutKind.Global => draft.SelectedQuickPanelGlobalGroupId,
            _ => draft.SelectedQuickPanelContextGroupId
        };
        var isDefault = layout.Id == selectedId;
        DefaultLayout.Content = text.Text(isDefault ? "CurrentDefault" : "DefaultLayout");
        DefaultLayout.IsEnabled = !isDefault;
        RemoveLayout.IsEnabled = layout.Kind switch
        {
            LayoutKind.Radial => draft.RadialPages.Count > 1,
            LayoutKind.Global => draft.QuickPanelGlobalGroups.Count > 1,
            _ => true
        };
    }

    private void LayoutNameChanged(object sender, TextChangedEventArgs e)
    {
        if (updating || SelectedLayout is not { } layout)
            return;
        var name = LayoutName.Text.Trim();
        if (layout.Kind == LayoutKind.Radial)
        {
            var page = SelectedPage;
            var updated = page with { Name = name.Length == 0 ? new RadialPage().Name : name };
            draft.RadialPages[draft.RadialPages.IndexOf(page)] = updated;
            name = text.RadialName(updated);
        }
        else
        {
            var groups = Groups(layout.Kind);
            var group = SelectedGroup;
            var updated = group with { Name = name.Length == 0 ? new QuickPanelGroup().Name : name };
            groups[groups.IndexOf(group)] = updated;
            name = text.GroupName(updated);
        }
        layout.Rename(text.Text("LayoutChoice", name, KindName(layout.Kind)));
    }

    private void LayoutProcessChanged(object sender, TextChangedEventArgs e)
    {
        if (updating || SelectedLayout is not { } layout || layout.Kind == LayoutKind.Global)
            return;
        var process = NullIfEmpty(ContextProcess.Text);
        if (layout.Kind == LayoutKind.Radial)
        {
            var page = SelectedPage;
            draft.RadialPages[draft.RadialPages.IndexOf(page)] = page with { ContextProcessName = process };
        }
        else
        {
            var group = SelectedGroup;
            var groups = Groups(layout.Kind);
            groups[groups.IndexOf(group)] = group with { ContextProcessName = process };
        }
    }

    private void AddRadialClicked(object sender, RoutedEventArgs e) => AddMenuLayout(LayoutKind.Radial);
    private void AddGlobalClicked(object sender, RoutedEventArgs e) => AddMenuLayout(LayoutKind.Global);
    private void AddContextClicked(object sender, RoutedEventArgs e) => AddMenuLayout(LayoutKind.Context);

    private void AddMenuLayout(LayoutKind kind)
    {
        var id = Guid.NewGuid().ToString("N");
        if (kind == LayoutKind.Radial)
            draft.RadialPages.Add(new RadialPage { Id = id }.Normalize());
        else
            Groups(kind).Add(new QuickPanelGroup { Id = id }.Normalize());
        RefreshLayouts(kind, id);
        LayoutName.Focus(FocusState.Programmatic);
    }

    private async void RemoveLayoutClicked(object sender, RoutedEventArgs e)
    {
        if (SelectedLayout is not { } layout)
            return;
        var confirm = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = text.Text("RemoveLayout"),
            Content = text.Text("RemoveLayoutPrompt", layout.Name),
            PrimaryButtonText = text.Text("RemoveLayout"),
            CloseButtonText = text.Text("Cancel"),
            DefaultButton = ContentDialogButton.Close
        };
        if (await confirm.ShowAsync() != ContentDialogResult.Primary)
            return;

        if (layout.Kind == LayoutKind.Radial)
        {
            draft.RadialPages.RemoveAll(page => page.Id == layout.Id);
            foreach (var page in draft.RadialPages)
            {
                for (var index = 0; index < RadialLayout.SlotCount; index++)
                {
                    if (string.Equals(page.ChildPageIds[index], layout.Id, StringComparison.OrdinalIgnoreCase))
                        page.ChildPageIds[index] = null;
                }
            }
        }
        else
            Groups(layout.Kind).RemoveAll(group => group.Id == layout.Id);

        // Repair only selection IDs. Keep other unsaved edits, including folders
        // that the user has created and is still filling in.
        draft = draft with
        {
            SelectedRadialPageId = layout.Kind == LayoutKind.Radial && draft.SelectedRadialPageId == layout.Id
                ? draft.RadialPages[0].Id : draft.SelectedRadialPageId,
            SelectedQuickPanelGlobalGroupId = layout.Kind == LayoutKind.Global && draft.SelectedQuickPanelGlobalGroupId == layout.Id
                ? draft.QuickPanelGlobalGroups[0].Id : draft.SelectedQuickPanelGlobalGroupId,
            SelectedQuickPanelContextGroupId = layout.Kind == LayoutKind.Context && draft.SelectedQuickPanelContextGroupId == layout.Id
                ? draft.QuickPanelContextGroups.FirstOrDefault()?.Id : draft.SelectedQuickPanelContextGroupId
        };
        RefreshLayouts(layout.Kind, null);
    }

    private void DefaultLayoutClicked(object sender, RoutedEventArgs e)
    {
        if (SelectedLayout is not { } layout)
            return;
        draft = layout.Kind switch
        {
            LayoutKind.Radial => draft with { SelectedRadialPageId = layout.Id },
            LayoutKind.Global => draft with { SelectedQuickPanelGlobalGroupId = layout.Id },
            _ => draft with { SelectedQuickPanelContextGroupId = layout.Id }
        };
        RefreshLayoutActions();
    }

    private void RefreshSlots(int selected)
    {
        if (SelectedLayout is not { } layout)
            return;
        var radial = layout.Kind == LayoutKind.Radial;
        var count = radial ? RadialLayout.SlotCount : PanelSlots.Count;
        updating = true;
        BackFolder.Visibility = folderSlots.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        SlotIndex.ItemsSource = Enumerable.Range(0, count).Select(index =>
        {
            var number = text.Text("SlotNumber", index + 1);
            if (!radial)
                return number;
            var ring = index < RadialLayout.InnerCount ? "Inner" :
                index < RadialLayout.InnerCount + RadialLayout.MiddleCount ? "Middle" : "Outer";
            return text.Text("RingSlot", number, text.Text(ring));
        }).ToArray();
        SlotIndex.SelectedIndex = Math.Clamp(selected, 0, count - 1);
        updating = false;
        RefreshAssignment();
    }

    private void SlotChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!updating)
            RefreshAssignment();
    }

    private void RefreshAssignment()
    {
        if (SelectedLayout is not { } layout || SlotIndex.SelectedIndex is not (>= 0 and var index))
            return;
        var radial = layout.Kind == LayoutKind.Radial;
        var slot = radial ? null : PanelSlots[index];
        var extensionId = radial ? SelectedPage.Slots[index] : slot?.ExtensionId;
        var childId = radial ? SelectedPage.ChildPageIds[index] : null;
        List<Assignment> choices =
        [
            new(AssignmentKind.Empty, null, text.Text("Empty")),
            .. commands.Select(command => new Assignment(AssignmentKind.Extension, command.Id, command.Title))
        ];

        if (extensionId is not null && !choices.Any(choice =>
            string.Equals(choice.Id, extensionId, StringComparison.OrdinalIgnoreCase)))
            choices.Add(new(AssignmentKind.Extension, extensionId, text.Text("Unavailable", extensionId)));

        if (radial)
        {
            choices.AddRange(draft.RadialPages.Where(page => page.Id != layout.Id)
                .Select(page => new Assignment(AssignmentKind.Page, page.Id, text.Text("ChildPage", text.RadialName(page)))));
            if (childId is not null && !choices.Any(choice => choice.Kind == AssignmentKind.Page &&
                string.Equals(choice.Id, childId, StringComparison.OrdinalIgnoreCase)))
                choices.Add(new(AssignmentKind.Page, childId, text.Text("Unavailable", childId)));
        }
        else
        {
            choices.Add(slot?.IsFolder == true
                ? new(AssignmentKind.Folder, null, text.FolderName(slot))
                : new(AssignmentKind.NewFolder, null, text.Text("Folder")));
        }

        var kind = childId is not null ? AssignmentKind.Page : extensionId is not null ? AssignmentKind.Extension :
            slot?.IsFolder == true ? AssignmentKind.Folder : AssignmentKind.Empty;
        updating = true;
        AssignedAction.ItemsSource = choices;
        AssignedAction.SelectedItem = choices.First(choice => choice.Kind == kind &&
            string.Equals(choice.Id, childId ?? extensionId, StringComparison.OrdinalIgnoreCase));
        EditFolder.Visibility = kind == AssignmentKind.Folder ? Visibility.Visible : Visibility.Collapsed;
        SlotLabel.Visibility = radial || kind == AssignmentKind.Folder ? Visibility.Visible : Visibility.Collapsed;
        SlotLabel.Header = text.Text(radial ? "SlotTitle" : "FolderName");
        SlotLabel.Text = (radial ? SelectedPage.SlotTitles[index] : slot?.FolderName) ?? "";
        updating = false;
    }

    private void AssignmentChanged(object sender, SelectionChangedEventArgs e)
    {
        if (updating || SelectedLayout is not { } layout || SlotIndex.SelectedIndex < 0 ||
            AssignedAction.SelectedItem is not Assignment action || action.Kind == AssignmentKind.Folder)
            return;

        var index = SlotIndex.SelectedIndex;
        if (layout.Kind == LayoutKind.Radial)
        {
            var page = SelectedPage;
            page.Slots[index] = action.Kind == AssignmentKind.Extension ? action.Id : null;
            page.ChildPageIds[index] = action.Kind == AssignmentKind.Page ? action.Id : null;
        }
        else
        {
            PanelSlots[index] = action.Kind switch
            {
                AssignmentKind.Extension => new QuickPanelSlot { ExtensionId = action.Id },
                AssignmentKind.NewFolder => new QuickPanelSlot
                {
                    ItemType = "folder",
                    FolderSlotItems = Enumerable.Repeat<QuickPanelSlot?>(null, QuickPanelSlot.FolderSlotCount).ToList()
                },
                _ => null
            };
        }
        RefreshAssignment();
    }

    private void SlotLabelChanged(object sender, TextChangedEventArgs e)
    {
        if (updating || SelectedLayout is not { } layout || SlotIndex.SelectedIndex < 0)
            return;
        var index = SlotIndex.SelectedIndex;
        var label = NullIfEmpty(SlotLabel.Text);
        if (layout.Kind == LayoutKind.Radial)
            SelectedPage.SlotTitles[index] = label;
        else if (PanelSlots[index] is { IsFolder: true } folder)
            PanelSlots[index] = folder with { FolderName = label };
    }

    private void EditFolderClicked(object sender, RoutedEventArgs e)
    {
        if (SlotIndex.SelectedIndex >= 0 && PanelSlots[SlotIndex.SelectedIndex] is { IsFolder: true } folder)
        {
            folderSlots.Push((folder.FolderSlotItems, SlotIndex.SelectedIndex));
            RefreshSlots(0);
        }
    }

    private void BackFolderClicked(object sender, RoutedEventArgs e)
    {
        if (folderSlots.TryPop(out var folder))
            RefreshSlots(folder.ParentIndex);
    }

    private static string? NullIfEmpty(string input) => string.IsNullOrWhiteSpace(input) ? null : input.Trim();
}

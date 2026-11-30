using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;
using YequToolCollection.Contracts.Ipc;
using YequToolCollection.Features.Yanzi.Menus;

namespace YequToolCollection.Features.Yanzi.WinUI;

public sealed partial class QuickPanelWindow : Window
{
    private readonly YanziText text;
    private readonly IReadOnlyList<QuickPanelGroup> availableGroups;
    private readonly Func<string, string?> getTitle;
    private bool localizing;
    private readonly Action<string> execute;
    private readonly Stack<IReadOnlyList<QuickPanelSlot?>> folders = new();

    internal QuickPanelWindow(YanziText text, IReadOnlyList<QuickPanelGroup> groups, QuickPanelGroup selected,
        Func<string, string?> getTitle, Action<string> execute)
    {
        (this.text, availableGroups, this.getTitle, this.execute) = (text, groups, getTitle, execute);
        InitializeComponent();
        YanziWindowPlacement.ConfigurePopup(this);
        for (var column = 0; column < QuickPanelGroup.Columns; column++)
            Slots.ColumnDefinitions.Add(new ColumnDefinition());

        SetGroupNames();
        Groups.SelectedIndex = availableGroups.ToList().IndexOf(selected);
        text.Attach(Root, Localize);
    }

    private void SetGroupNames() =>
        Groups.ItemsSource = availableGroups.Select(group => new GroupChoice(group, text.GroupName(group))).ToArray();

    private void Localize()
    {
        Title = text["YanziPanel"];
        Back.Content = text.Text("Back");
        CloseButton.Content = text.Text("Close");
        AutomationProperties.SetName(Groups, text.Text("PanelGroup"));
        var selection = Groups.SelectedIndex;
        localizing = true;
        SetGroupNames();
        Groups.SelectedIndex = selection;
        localizing = false;
        if (folders.Count > 0)
            RenderSlots();
    }

    internal FrameworkElement Surface => Root;

    internal void ShowAt(ScreenPoint point, bool gesture)
    {
        YanziWindowPlacement.Place(this, point, 440, 290, centered: false);
        if (gesture)
            AppWindow.Show(false);
        else
            Activate();
    }

    private void GroupChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!localizing && Groups.SelectedItem is GroupChoice { Group: var group })
        {
            folders.Clear();
            folders.Push(group.SlotItems);
            RenderSlots();
        }
    }

    private void RenderSlots()
    {
        var items = folders.Peek();
        Slots.Children.Clear();
        Slots.RowDefinitions.Clear();
        Back.Visibility = folders.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        for (var index = 0; index < items.Count; index++)
        {
            var item = items[index];
            var id = item?.ExtensionId;
            var title = item?.IsFolder == true ? text.FolderName(item) : id is not null ? getTitle(id) : null;
            if (index % QuickPanelGroup.Columns == 0)
                Slots.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var button = new Button
            {
                Content = new TextBlock { Text = title ?? "·", TextTrimming = TextTrimming.CharacterEllipsis },
                HorizontalAlignment = HorizontalAlignment.Stretch,
                MinHeight = 54,
                IsEnabled = title is not null
            };
            AutomationProperties.SetName(button, title ?? (id is null ? text.Text("EmptySlot", index + 1) : text.Text("Unavailable", id)));
            if (title is not null)
                ToolTipService.SetToolTip(button, title);
            Grid.SetColumn(button, index % QuickPanelGroup.Columns);
            Grid.SetRow(button, index / QuickPanelGroup.Columns);
            button.Click += (_, _) =>
            {
                if (item?.IsFolder == true)
                {
                    folders.Push(item.FolderSlotItems);
                    RenderSlots();
                }
                else if (id is not null)
                {
                    Close();
                    execute(id);
                }
            };
            Slots.Children.Add(button);
        }
    }

    private void BackClicked(object sender, RoutedEventArgs e)
    {
        if (folders.Count > 1)
        {
            folders.Pop();
            RenderSlots();
        }
    }

    private sealed record GroupChoice(QuickPanelGroup Group, string Name);

    private void CloseClicked(object sender, RoutedEventArgs e) => Close();

    private void RootKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape)
            Close();
    }
}

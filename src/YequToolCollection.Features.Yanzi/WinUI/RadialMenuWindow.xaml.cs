using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using VirtualKey = Windows.System.VirtualKey;
using YequToolCollection.Contracts.Ipc;
using YequToolCollection.Features.Yanzi.Menus;

namespace YequToolCollection.Features.Yanzi.WinUI;

public sealed partial class RadialMenuWindow : Window
{
    private const int RingOutlines = 4;
    private readonly YanziText text;
    private readonly IReadOnlyList<RadialPage> pages;
    private readonly DispatcherQueueTimer pointerTimer;
    private readonly Func<string, string?> getTitle;
    private readonly Action<string> execute;
    private readonly Stack<RadialPage> back = new();
    private RadialPage page;
    private ScreenPoint? gestureAnchor;
    private double scale;

    internal RadialMenuWindow(YanziText text, RadialPage initial, IReadOnlyList<RadialPage> pages,
        Func<string, string?> getTitle, Action<string> execute)
    {
        (this.text, page, this.pages, this.getTitle, this.execute) = (text, initial, pages, getTitle, execute);
        InitializeComponent();
        YanziWindowPlacement.ConfigurePopup(this);
        pointerTimer = DispatcherQueue.CreateTimer();
        pointerTimer.Interval = TimeSpan.FromMilliseconds(16);
        pointerTimer.Tick += (_, _) => Highlight(HitTest(YanziWindowPlacement.Cursor));
        Closed += (_, _) => pointerTimer.Stop();
        text.Attach(Root, RenderPage);
    }

    internal FrameworkElement Surface => Root;

    internal void ShowAt(ScreenPoint point, bool gesture)
    {
        gestureAnchor = gesture ? point : null;
        scale = YanziWindowPlacement.Place(this, point, 560, 560, clamp: !gesture);
        if (gesture)
        {
            AppWindow.Show(false);
            pointerTimer.Start();
        }
        else
            Activate();
    }

    internal void Release(ScreenPoint point)
    {
        pointerTimer.Stop();
        if (HitTest(point) is not { } index || !Select(index))
            Close();
    }

    private int? HitTest(ScreenPoint point) => gestureAnchor is { } anchor
        ? RadialLayout.HitTest((point.X - anchor.X) / scale, (point.Y - anchor.Y) / scale) : null;

    private void Highlight(int? index)
    {
        var selected = index is { } slot && CanvasRoot.Children[RingOutlines + slot] is Button { IsEnabled: true }
            ? index : null;
        for (var slotIndex = 0; slotIndex < RadialLayout.SlotCount; slotIndex++)
            CanvasRoot.Children[RingOutlines + slotIndex].Opacity = selected is null || selected == slotIndex ? 1 : 0.58;
    }

    private void RenderPage()
    {
        while (CanvasRoot.Children.Count > RingOutlines)
            CanvasRoot.Children.RemoveAt(CanvasRoot.Children.Count - 1);
        Title = text["YanziRadial"];
        PageName.Text = text.RadialName(page);
        Center.Content = text.Text(back.Count > 0 ? "Back" : "Cancel");

        for (var index = 0; index < RadialLayout.SlotCount; index++)
        {
            var slot = index;
            var id = page.Slots[slot];
            var child = GetChildPage(slot);
            var extension = id is null ? null : getTitle(id);
            var title = page.SlotTitles[slot] ?? (child is null ? extension : text.RadialName(child));
            var button = new Button
            {
                Content = new TextBlock { Text = title ?? "·", TextTrimming = TextTrimming.CharacterEllipsis },
                Width = 48,
                Height = 36,
                Padding = new Thickness(4),
                IsEnabled = child is not null || extension is not null
            };
            var label = title ?? (id is null ? text.Text("EmptySlot", index + 1) : text.Text("Unavailable", id));
            AutomationProperties.SetName(button, label);
            ToolTipService.SetToolTip(button, label);
            var (x, y) = RadialLayout.GetSlotCenter(index);
            Canvas.SetLeft(button, 280 + x - 24);
            Canvas.SetTop(button, 280 + y - 18);
            button.Click += (_, _) => Select(slot);
            CanvasRoot.Children.Add(button);
        }
    }

    private RadialPage? GetChildPage(int index) => pages.FirstOrDefault(candidate =>
        string.Equals(candidate.Id, page.ChildPageIds[index], StringComparison.OrdinalIgnoreCase) &&
        candidate != page && !back.Contains(candidate));

    private bool Select(int index)
    {
        if (GetChildPage(index) is { } child)
        {
            back.Push(page);
            page = child;
            if (gestureAnchor is { } anchor)
            {
                gestureAnchor = null;
                YanziWindowPlacement.Place(this, anchor, 560, 560);
                Activate();
            }
            RenderPage();
            return true;
        }

        if (page.Slots[index] is not { } id || getTitle(id) is null)
            return false;

        Close();
        execute(id);
        return true;
    }

    private void CenterClicked(object sender, RoutedEventArgs e)
    {
        if (back.TryPop(out var parent))
        {
            page = parent;
            RenderPage();
        }
        else
            Close();
    }

    private void RootKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape)
            Close();
    }
}

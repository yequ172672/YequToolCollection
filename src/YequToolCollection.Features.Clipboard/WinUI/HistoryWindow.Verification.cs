using System.Runtime.InteropServices;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using YequToolCollection.Features.Clipboard.Core;

namespace YequToolCollection.Features.Clipboard.WinUI;

public sealed partial class HistoryWindow
{
    private async Task VerifyClearAsync(long taggedId)
    {
        long untaggedId = await profile.History.SaveAsync(new ClipboardEntry
        {
            Content = "WinUI untagged clear fixture",
            ContentType = ClipboardContentType.Text,
            SourceApp = "Manual"
        }, deduplicate: false);
        await model.RefreshAsync();
        ClearClick(ClearButton, new RoutedEventArgs());
        HidePanel();
        for (int i = 0; i < 100 && (IsVisible || actionsInProgress != 0); i++) await Task.Delay(25);
        if (IsVisible || actionsInProgress != 0)
            throw new InvalidOperationException("History did not dismiss the pending clear confirmation before hiding.");
        await ShowPanelAsync(focusSearch: false);
        if (VisualTreeHelper.GetOpenPopupsForXamlRoot(Root.XamlRoot).Any(popup => popup.Child is ContentDialog))
            throw new InvalidOperationException("Reopening History restored the dismissed clear confirmation.");
        await RespondToClearAsync(confirm: false);
        if (await workspace.GetAsync(untaggedId) is null || await workspace.GetAsync(taggedId) is null)
            throw new InvalidOperationException("Cancelling clear removed a Clipboard fixture.");

        await RespondToClearAsync(confirm: true);
        if (await workspace.GetAsync(untaggedId) is not null || await workspace.GetAsync(taggedId) is null ||
            model.Items.Any(item => item.Id == untaggedId))
            throw new InvalidOperationException("Confirming clear did not remove only the untagged Clipboard fixture.");

        await model.FilterAsync(ClipboardContentType.Text, "Annotation");
        await RespondToClearAsync(confirm: false);
        if (await workspace.GetAsync(taggedId) is null)
            throw new InvalidOperationException("Cancelling scoped clear removed the tagged Clipboard fixture.");
        await RespondToClearAsync(confirm: true);
        if (await workspace.GetAsync(taggedId) is not null || model.Items.Any(item => item.Id == taggedId))
            throw new InvalidOperationException("Confirming scoped clear did not remove the tagged Clipboard fixture.");
        await model.FilterAsync(null, null);

        async Task RespondToClearAsync(bool confirm)
        {
            string title = presentation.Text(model.TagFilter is null ? "ClearHistory" : "ForceClearHistory");
            string message = presentation.Text(model.TagFilter is null ? "ClearToolbarConfirm" : "ForceClearTagConfirm");
            InvokeButton(ClearButton);
            Button? response = null;
            for (int i = 0; i < 100 && response is null; i++)
            {
                await Task.Delay(25);
                var dialog = VisualTreeHelper.GetOpenPopupsForXamlRoot(Root.XamlRoot)
                    .Select(popup => popup.Child).OfType<ContentDialog>().SingleOrDefault();
                if (dialog?.Title is string actualTitle && actualTitle == title &&
                    dialog.Content is string content && content.EndsWith(message, StringComparison.Ordinal))
                    response = Descendants(dialog).OfType<Button>()
                        .FirstOrDefault(button => button.Name == (confirm ? "PrimaryButton" : "CloseButton"));
            }
            if (response is null || !IsVisible)
                throw new InvalidOperationException($"Clipboard clear dialog did not open. Status={Status.Text}");
            InvokeButton(response);
            for (int i = 0; i < 100 && actionsInProgress != 0; i++) await Task.Delay(25);
            if (actionsInProgress != 0 || !IsVisible || Status.Text == presentation.Text("ActionError"))
                throw new InvalidOperationException($"Clipboard clear dialog did not complete. Status={Status.Text}");
        }
    }

    private static void InvokeButton(Button button)
    {
        var peer = FrameworkElementAutomationPeer.CreatePeerForElement(button);
        ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)).Invoke();
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }

    private const uint PreviousWindow = 3; // GW_HWNDPREV
    private const uint OwnerWindow = 4; // GW_OWNER
    private const int ExtendedStyleIndex = -20;
    private const int TopmostStyle = 0x00000008;

    private void VerifyAuxiliaryZOrder(Window window)
    {
        var history = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var auxiliary = WinRT.Interop.WindowNative.GetWindowHandle(window);
        if ((GetWindowLong(history, ExtendedStyleIndex) & TopmostStyle) == 0)
            throw new InvalidOperationException("Clipboard history lost WS_EX_TOPMOST.");
        if (GetWindow(auxiliary, OwnerWindow) != history)
            throw new InvalidOperationException($"{window.Title} is missing its Clipboard history owner.");
        for (var above = GetWindow(history, PreviousWindow); above != 0; above = GetWindow(above, PreviousWindow))
            if (above == auxiliary) return;
        throw new InvalidOperationException($"{window.Title} is behind Clipboard history.");
    }

    private static void VerifySettingsDetached(Window window)
    {
        var handle = WinRT.Interop.WindowNative.GetWindowHandle(window);
        if (!window.AppWindow.IsVisible || GetWindow(handle, OwnerWindow) != 0 ||
            (GetWindowLong(handle, ExtendedStyleIndex) & TopmostStyle) != 0)
            throw new InvalidOperationException("Clipboard settings did not return to an independent window after history hid.");
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint GetWindow(nint window, uint command);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW", ExactSpelling = true)]
    private static extern int GetWindowLong(nint window, int index);

    private async Task VerifyHistoryCardsAsync(long imageId, long textId)
    {
        HistoryCard? Card(long id) => cards.FirstOrDefault(card => card.DataContext is ClipboardEntry entry && entry.Id == id);
        bool HasImage(DependencyObject? element) => element != null && Descendants(element).OfType<Image>().Any(image => image.Source != null);
        for (int i = 0; i < 100 && (!HasImage(Card(imageId)) || !HasImage(Preview)); i++)
        {
            Root.UpdateLayout();
            await Task.Delay(25);
        }
        if (model.Selected?.Id != imageId || !HasImage(Preview) || !HasImage(Card(imageId)))
            throw new InvalidOperationException($"First image selection, detail or row thumbnail failed: {model.Selected?.Id == imageId}, {HasImage(Preview)}, {HasImage(Card(imageId))}.");
        var viewer = Descendants(Preview).OfType<ScrollViewer>().FirstOrDefault();
        if (viewer?.Content is not Viewbox { Child: Image { Stretch: Stretch.Uniform } } ||
            viewer.ViewportWidth <= 0 || viewer.ViewportHeight <= 0 || viewer.ZoomFactor != 1 ||
            viewer.ScrollableWidth > 1 || viewer.ScrollableHeight > 1)
            throw new InvalidOperationException("The Clipboard image did not fit in the initial preview viewport.");
        var textCard = Card(textId) ?? throw new InvalidOperationException("Text card was not realized.");
        var labels = Descendants(textCard).OfType<TextBlock>().Select(label => label.Text).ToArray();
        if (!labels.Any(text => text.Contains("WinUI smoke")) || !labels.Any(text => text.Contains("Clipboard row note")))
            throw new InvalidOperationException("Rendered history card lost its tags or note.");
        var imageCard = Card(imageId)!;
        var summary = (FrameworkElement)textCard.FindName("Summary");
        var tags = (FrameworkElement)textCard.FindName("TagLine");
        var emptyCard = new HistoryCard();
        await emptyCard.RenderAsync(new ClipboardEntry { ContentType = ClipboardContentType.Url, Preview = "https://example.test" },
            presentation, currentSettings(), revealed: false, slot: 0, workspace.GetAsync);
        Root.UpdateLayout();

        var textThumbnail = (FrameworkElement)textCard.FindName("ThumbnailFrame");
        var imageThumbnail = (FrameworkElement)imageCard.FindName("ThumbnailFrame");
        var emptyAnnotations = (FrameworkElement)emptyCard.FindName("Annotations");
        double summaryX = summary.TransformToVisual(textCard).TransformPoint(default).X;
        double tagsX = tags.TransformToVisual(textCard).TransformPoint(default).X;
        if (textThumbnail.Visibility != Visibility.Collapsed || imageThumbnail.Visibility != Visibility.Visible ||
            emptyAnnotations.Visibility != Visibility.Collapsed || Math.Abs(summaryX - tagsX) > 1)
            throw new InvalidOperationException($"History card alignment failed. Thumbnails={textThumbnail.Visibility}/{imageThumbnail.Visibility}; empty annotations={emptyAnnotations.Visibility}; left edges={summaryX}/{tagsX}.");
        if (Math.Abs(ListColumn.ActualWidth - DetailColumn.ActualWidth) > 1 ||
            !Descendants(TypeFilter).OfType<TextBlock>().Any(label => label.Text == presentation.Text("All")) ||
            !Descendants(TagFilter).OfType<TextBlock>().Any(label => label.Text == presentation.Text("AllTags")))
            throw new InvalidOperationException("History did not render equal panes and both filter rows.");
        if (TopButton.TransformToVisual(Root).TransformPoint(default).X >=
            MoreButton.TransformToVisual(Root).TransformPoint(default).X)
            throw new InvalidOperationException("Back to Top did not precede Load More in the history footer.");

        viewer.ChangeView(null, null, 3, disableAnimation: true);
        for (int i = 0; i < 100 && (viewer.ZoomFactor != 3 ||
            Math.Max(viewer.ScrollableWidth, viewer.ScrollableHeight) <= 1); i++) await Task.Delay(25);
        if (viewer.ZoomFactor != 3 || Math.Max(viewer.ScrollableWidth, viewer.ScrollableHeight) <= 1)
            throw new InvalidOperationException("The Clipboard image could not be zoomed beyond the viewport.");
        viewer.ChangeView(viewer.ScrollableWidth / 2, viewer.ScrollableHeight / 2, null, disableAnimation: true);
        for (int i = 0; i < 100 && viewer.HorizontalOffset <= 0 && viewer.VerticalOffset <= 0; i++) await Task.Delay(25);
        if (viewer.HorizontalOffset <= 0 && viewer.VerticalOffset <= 0)
            throw new InvalidOperationException("The zoomed Clipboard image could not be panned.");

        var imageEntry = model.Items.Single(entry => entry.Id == imageId);
        await model.SelectAsync(model.Items.Single(entry => entry.Id == textId));
        if (model.Detail?.Id != textId || imageZoomViewer != null)
            throw new InvalidOperationException("Selecting text did not clear the image viewport.");
        await model.SelectAsync(imageEntry);
        for (int i = 0; i < 100 && imageZoomViewer is not { ViewportWidth: > 0, ViewportHeight: > 0 }; i++)
            await Task.Delay(25);
        if (model.Detail?.Id != imageId || ReferenceEquals(imageZoomViewer, viewer) ||
            imageZoomViewer is not { ZoomFactor: 1, HorizontalOffset: 0, VerticalOffset: 0, ViewportWidth: > 0, ViewportHeight: > 0 })
            throw new InvalidOperationException("Returning to the Clipboard image did not reset zoom and pan.");

        hoverCard = textCard;
        await PreviewHoverAsync();
        Root.UpdateLayout();
        if (model.Detail?.Id != textId || !Descendants(Preview).OfType<TextBox>().Any(box => box.Text == model.Detail.Content))
            throw new InvalidOperationException($"Hover did not preview the text fixture. Detail={model.Detail?.Id}, expected={textId}, content={Preview.Content?.GetType().Name}.");
        StopHover();
        if (!AnnotationButton.IsEnabled || !NoteButton.IsEnabled || !TranslateButton.IsEnabled)
            throw new InvalidOperationException("The text preview footer did not enable its editing actions.");
        TagsAnnotationClick(AnnotationButton, new RoutedEventArgs());
        NoteAnnotationClick(NoteButton, new RoutedEventArgs());
        if (activeTags?.Visibility != Visibility.Visible || activeNote?.Visibility != Visibility.Visible)
            throw new InvalidOperationException("The preview footer did not open the inline tag and note editors.");
        TagsAnnotationClick(AnnotationButton, new RoutedEventArgs());
        NoteAnnotationClick(NoteButton, new RoutedEventArgs());
        await SetSwitchAsync(SplitOption, "app.split_view", false);
        Root.UpdateLayout();
        if (DetailPane.Visibility != Visibility.Collapsed || DetailColumn.ActualWidth > 1 ||
            Math.Abs(ListColumn.ActualWidth - Panes.ActualWidth) > 1)
            throw new InvalidOperationException("Turning off Preview did not return the full width to the list.");
        await SetSwitchAsync(SplitOption, "app.split_view", true);
        Root.UpdateLayout();
        if (DetailPane.Visibility != Visibility.Visible || Math.Abs(ListColumn.ActualWidth - DetailColumn.ActualWidth) > 1)
            throw new InvalidOperationException("Turning on Preview did not restore the equal split.");
        bool keepOnTop = KeepOption.IsOn;
        await SetSwitchAsync(KeepOption, "app.window_pinned", !keepOnTop);
        await SetSwitchAsync(KeepOption, "app.window_pinned", keepOnTop);
        if (AppWindow.Presenter is not OverlappedPresenter { HasBorder: true, HasTitleBar: false, IsResizable: true, IsAlwaysOnTop: true })
            throw new InvalidOperationException("Clipboard history has incorrect native window chrome.");
        var input = InputNonClientPointerSource.GetForWindowId(AppWindow.Id);
        var caption = input.GetRegionRects(NonClientRegionKind.Caption);
        var drag = DragSurface.TransformToVisual(Root).TransformPoint(default);
        var settings = SettingsButton.TransformToVisual(Root).TransformPoint(default);
        var close = CloseButton.TransformToVisual(Root).TransformPoint(default);
        double scale = Root.XamlRoot.RasterizationScale;
        if (caption is not [var region] || region.X != (int)Math.Floor(drag.X * scale) ||
            region.Y != (int)Math.Floor(drag.Y * scale) || region.Width <= 0 || region.Height <= 0 ||
            region.X + region.Width > Math.Min(settings.X, close.X) * scale)
            throw new InvalidOperationException("The native history caption overlaps the resize border or header buttons.");

        async Task SetSwitchAsync(ToggleSwitch control, string key, bool enabled)
        {
            control.IsOn = enabled;
            for (int i = 0; i < 100 && savingLayout; i++) await Task.Delay(25);
            if (savingLayout || control.IsOn != enabled || currentSettings().Enabled(key) != enabled)
                throw new InvalidOperationException($"The Clipboard switch did not persist {key}.");
        }
    }
}

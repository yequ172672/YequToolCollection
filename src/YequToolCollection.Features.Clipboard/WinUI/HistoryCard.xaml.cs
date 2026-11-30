using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage;
using Windows.Storage.FileProperties;
using YequToolCollection.Features.Clipboard.Core;
using YequToolCollection.UI;

namespace YequToolCollection.Features.Clipboard.WinUI;

public sealed partial class HistoryCard : UserControl
{
    internal FrameworkElement PinDragHandle => PinHandle;

    private CancellationTokenSource? thumbnailWork;
    private ClipboardEntry? imageEntry;
    internal event Action<HistoryCard>? PasteRequested;
    internal event Action<HistoryCard>? MenuRequested;
    internal FrameworkElement MenuAnchor => MoreActions;
    internal static string MoreActionsLabel(Presentation presentation) =>
        presentation.Language is "zh" or "tw" ? "更多操作" : "More actions";
    private void QuickClick(object sender, RoutedEventArgs args) => PasteRequested?.Invoke(this);
    private void MenuClick(object sender, RoutedEventArgs args) => MenuRequested?.Invoke(this);
    private string? iconPath;
    private static readonly Dictionary<string, BitmapImage> AppIcons = new(StringComparer.OrdinalIgnoreCase);

    public HistoryCard()
    {
        InitializeComponent();
        Unloaded += (_, _) => ClearThumbnail();
    }

    private async Task SourceIconAsync(string? path)
    {
        if (path == iconPath && SourceIcon.Source != null) return;
        iconPath = path;
        SourceIcon.Source = null;
        SourceIcon.Visibility = Visibility.Collapsed;
        if (string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path)) return;
        try
        {
            if (!AppIcons.TryGetValue(path, out var icon))
            {
                var file = await StorageFile.GetFileFromPathAsync(path);
                using var stream = await file.GetThumbnailAsync(ThumbnailMode.SingleItem, 24);
                if (stream == null || iconPath != path) return;
                icon = new BitmapImage { DecodePixelWidth = 24 };
                await icon.SetSourceAsync(stream);
                if (AppIcons.Count >= 128) AppIcons.Clear();
                AppIcons[path] = icon;
            }
            if (iconPath != path) return;
            SourceIcon.Source = icon;
            SourceIcon.Visibility = Visibility.Visible;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or System.Runtime.InteropServices.COMException) { }
    }

    private void ClearThumbnail()
    {
        thumbnailWork?.Cancel();
        thumbnailWork?.Dispose();
        thumbnailWork = null;
        imageEntry = null;
        Thumbnail.Content = null;
        ThumbnailFrame.Visibility = Visibility.Collapsed;
    }

    internal async Task RenderAsync(ClipboardEntry? entry, Presentation presentation, AppSettings settings,
        bool revealed, int slot, Func<long, CancellationToken, Task<ClipboardEntry?>> get, IReadOnlyDictionary<string, string?>? tagColors = null, bool active = false)
    {
        bool masked = entry != null && PrivacyMaskingPolicy.ShouldMask(entry, settings, revealed);
        bool image = entry?.ContentType == ClipboardContentType.Image && !masked;
        if (!image || !ReferenceEquals(imageEntry, entry)) ClearThumbnail();
        if (entry == null)
        {
            Summary.Text = NoteLine.Text = SourceLine.Text = TypeBadge.Text = "";
            PinHandle.Visibility = Visibility.Collapsed;
            SourceMetadata.Visibility = Annotations.Visibility = RowActions.Visibility = Visibility.Collapsed;
            VisualStateManager.GoToState(this, "Normal", false);
            TagLine.Children.Clear();
            await SourceIconAsync(null);
            return;
        }

        bool compact = settings.Enabled("app.compact_mode");
        CardBody.Padding = compact ? new Thickness(7, 4, 7, 4) : new Thickness(11, 7, 11, 7);
        CardBody.BorderThickness = new Thickness(settings.Enabled("app.show_app_border") ? 1 : 0);
        VisualStateManager.GoToState(this, active ? "Highlighted" : "Normal", false);
        Summary.MaxLines = compact ? 1 : 2;
        RowActions.Visibility = PasteRequested != null && (!settings.Enabled("app.hide_unselected_item_actions") || active)
            ? Visibility.Visible : Visibility.Collapsed;
        QuickPaste.Content = presentation.Text("Paste");
        ToolTipService.SetToolTip(MoreActions, MoreActionsLabel(presentation));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(QuickPaste, presentation.Text("Paste"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(MoreActions, MoreActionsLabel(presentation));
        string kind = presentation.Text(entry.ContentType.ToString());
        TypeBadge.Text = kind;
        Summary.Text = masked ? entry.ContentType.IsText()
            ? PrivacyMaskingPolicy.FormatPreview(entry.Preview, entry.ContentType, PrivacyMaskingOptions.FromSettings(settings))
            : presentation.Text("Sensitive") : image ? kind : entry.Preview;
        Summary.FontSize = Math.Clamp(settings.Integer("app.clipboard_item_font_size", 14), 9, 36);
        double tagSize = Math.Clamp(settings.Integer("app.clipboard_tag_font_size", 12), 8, 32);
        TagLine.Children.Clear();
        foreach (var tag in entry.Tags)
        {
            var chip = new Border { Style = (Style)Resources["TagPillStyle"],
                Child = new TextBlock { Text = tag, FontSize = tagSize, TextTrimming = TextTrimming.CharacterEllipsis } };
            var color = tagColors?.GetValueOrDefault(tag);
            if (color is { Length: 7 } && color[0] == '#' && uint.TryParse(color.AsSpan(1),
                System.Globalization.NumberStyles.HexNumber, null, out uint rgb))
                chip.BorderBrush = new SolidColorBrush(global::Windows.UI.Color.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
            TagLine.Children.Add(chip);
        }
        string note = masked ? "" : string.Join(' ', entry.Note.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        NoteLine.Text = note;
        NoteLine.Visibility = note.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        TagLine.Visibility = entry.Tags.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        Annotations.Visibility = entry.Tags.Count > 0 || note.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        PinHandle.Visibility = entry.IsPinned || slot > 0 ? Visibility.Visible : Visibility.Collapsed;
        SlotLabel.Text = slot > 0 ? $"◆ {slot}" : "◆";
        ToolTipService.SetToolTip(PinHandle, presentation.Text("ReorderPinnedClip"));
        SourceLine.Text = entry.SourceApp;
        SourceMetadata.Visibility = entry.SourceApp.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        _ = SourceIconAsync(settings.Enabled("app.show_source_app_icon") ? entry.SourceAppPath : null);
        string? timestamp = (!compact || settings.Enabled("app.compact_show_time")) &&
            entry.Timestamp is > 0 and <= 253402300799999
            ? DateTimeOffset.FromUnixTimeMilliseconds(entry.Timestamp).ToLocalTime().ToString("g") : null;
        ToolTipService.SetToolTip(SourceMetadata, timestamp is null ? entry.SourceApp : $"{entry.SourceApp} · {timestamp}");
        ToolTipService.SetToolTip(TypeBadge, entry.SourceApp.Length == 0 ? timestamp : null);

        if (!image || ReferenceEquals(imageEntry, entry)) return;
        imageEntry = entry;
        ThumbnailFrame.Visibility = Visibility.Visible;
        var work = thumbnailWork = new();
        try
        {
            var detail = await get(entry.Id, work.Token);
            if (work.IsCancellationRequested || detail == null) return;
            var preview = PrivacyMaskingPolicy.ShouldMask(detail, settings, revealed) ? null :
                await ClipboardPreview.CreateAsync(detail, 120, presentation);
            if (!work.IsCancellationRequested)
            {
                if (preview is Image thumbnail) thumbnail.Stretch = Stretch.UniformToFill;
                Thumbnail.Content = preview;
            }
        }
        catch (OperationCanceledException) when (work.IsCancellationRequested) { }
        catch (Exception error)
        {
            System.Diagnostics.Trace.TraceWarning("History thumbnail: {0}", error.GetType().Name);
            if (!work.IsCancellationRequested) Thumbnail.Content = new TextBlock { Text = presentation.Text("Unavailable") };
        }
    }
}

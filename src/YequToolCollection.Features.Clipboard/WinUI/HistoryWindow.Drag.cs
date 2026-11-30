using Microsoft.UI.Xaml;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Streams;
using YequToolCollection.Features.Clipboard.Core;
using YequToolCollection.Features.Clipboard.Infrastructure;

namespace YequToolCollection.Features.Clipboard.WinUI;

public sealed partial class HistoryWindow
{
    private ClipboardEntry? dragItem;
    private bool draggingPin;

    private async void CardDragStarting(UIElement sender, DragStartingEventArgs args)
    {
        var card = (HistoryCard)sender;
        if (card.DataContext is not ClipboardEntry item) { args.Cancel = true; return; }
        StopHover();
        dragItem = item;
        var handle = card.PinDragHandle;
        var position = args.GetPosition(handle);
        draggingPin = item.IsPinned && position.X >= 0 && position.X <= handle.ActualWidth &&
            position.Y >= 0 && position.Y <= handle.ActualHeight && model.TypeFilter == null &&
            model.TagFilter == null && !ParsedSearchQuery.Parse(model.SearchText).IsSearch;
        if (draggingPin)
        {
            args.AllowedOperations = DataPackageOperation.Move;
            args.Data.SetData("ClipboardPlus.PinnedClip", item.Id.ToString());
            return;
        }
        var deferral = args.GetDeferral();
        try
        {
            if (await ReadVisibleAsync(item) is not { } full) { args.Cancel = true; return; }
            args.AllowedOperations = DataPackageOperation.Copy;
            var token = openedFileLifetime.Token;
            var payload = await new Win32PastePayloadResolver(profile.Attachments).ResolveAsync(full, false, token);
            if (full.ContentType.IsText()) args.Data.SetText(payload.Text);
            if (payload.Html is { } html) args.Data.SetHtmlFormat(HtmlFormatHelper.CreateHtmlFormat(html));
            if (full.ContentType == ClipboardContentType.Url && TryGetWebAddress(full.Content) is { } address)
                args.Data.SetWebLink(new Uri(address));
            foreach (var format in payload.Formats ?? [])
                if (format.Name == "Rich Text Format") args.Data.SetRtf(System.Text.Encoding.Latin1.GetString(format.Bytes.Span));
            var paths = payload.Files?.ToList() ?? [];
            if (full.ContentType == ClipboardContentType.Image && !payload.Image.IsEmpty)
            {
                string path = profile.Attachments.ResolveExistingPath(full.Content) ??
                    await ExportForExternalUseAsync(payload.Image, "." + ClipboardImages.Extension(payload.Image.Span), token);
                var file = await StorageFile.GetFileFromPathAsync(path);
                args.Data.SetBitmap(RandomAccessStreamReference.CreateFromFile(file));
                if (paths.Count == 0) paths.Add(path);
            }
            var files = new List<IStorageItem>();
            foreach (string path in paths)
            {
                if (File.Exists(path)) files.Add(await StorageFile.GetFileFromPathAsync(path));
                else if (Directory.Exists(path)) files.Add(await StorageFolder.GetFolderFromPathAsync(path));
            }
            if (files.Count != 0) args.Data.SetStorageItems(files);
        }
        catch (Exception error)
        {
            System.Diagnostics.Trace.TraceWarning("Clipboard drag: {0}", error.GetType().Name);
            args.Cancel = true;
        }
        finally
        {
            if (args.Cancel) dragItem = null;
            deferral.Complete();
        }
    }

    private void CardDragOver(object sender, DragEventArgs args)
    {
        if (draggingPin && dragItem != null && ((HistoryCard)sender).DataContext is ClipboardEntry { IsPinned: true } target &&
            target.Id != dragItem.Id) args.AcceptedOperation = DataPackageOperation.Move;
        args.Handled = true;
    }

    private async void CardDrop(object sender, DragEventArgs args)
    {
        if (!draggingPin || dragItem is not { } source || ((HistoryCard)sender).DataContext is not ClipboardEntry { IsPinned: true } target) return;
        args.Handled = true;
        var card = (HistoryCard)sender;
        bool before = args.GetPosition(card).Y < card.ActualHeight / 2;
        await RunAsync(async () =>
        {
            await model.ReorderPinsAsync(profile.History, source.Id, target.Id, before, openedFileLifetime.Token);
            await model.RefreshAsync();
        });
    }

    private void CardDropCompleted(UIElement sender, DropCompletedEventArgs args)
    {
        dragItem = null;
        draggingPin = false;
        if (args.DropResult == DataPackageOperation.Copy && !KeepOption.IsOn) HidePanel();
    }
}

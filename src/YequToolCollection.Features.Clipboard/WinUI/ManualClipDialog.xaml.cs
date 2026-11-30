using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Storage.Pickers;
using WinRT.Interop;
using YequToolCollection.Features.Clipboard.Core;
using YequToolCollection.UI;

namespace YequToolCollection.Features.Clipboard.WinUI;

public sealed partial class ManualClipDialog : ContentDialog
{
    private readonly Window owner;
    private readonly Presentation presentation;
    private readonly ClipboardEntry? original;
    private readonly string initialMarkup;
    private ClipboardEntry? draft;
    internal ClipboardEntry? Draft => draft;

    private sealed record TypeOption(ClipboardContentType? Type, string Label)
    {
        public override string ToString() => Label;
    }

    private ClipboardContentType? Chosen => (Kind.SelectedItem as TypeOption)?.Type;

    public ManualClipDialog(Window owner, Presentation presentation, ClipboardEntry? original = null, bool textOnly = false)
    {
        this.owner = owner;
        this.presentation = presentation;
        this.original = original;
        initialMarkup = original?.HtmlContent is { } stored ? RichClipboardFormats.Unpack(stored).Html : "";
        InitializeComponent();
        XamlRoot = ((FrameworkElement)owner.Content).XamlRoot;
        Title = presentation.Text(original is null ? "NewClip" : "EditClip");
        CloseButtonText = presentation.Text("Cancel");
        PrimaryButtonText = presentation.Text("Save");
        Kind.Header = presentation.Text("ClipType");
        Browse.Content = presentation.Text("Browse");
        Editor.Header = presentation.Text("ClipContent");
        var options = new[] { new TypeOption(null, presentation.Text("Automatic")) }
            .Concat(Enum.GetValues<ClipboardContentType>().Where(type => !textOnly || type.IsText())
                .Select(type => new TypeOption(type, presentation.Text(type.ToString())))).ToArray();
        Kind.ItemsSource = options;
        Kind.SelectedItem = options.FirstOrDefault(option => option.Type == original?.ContentType) ?? options[0];
        Editor.Text = original?.Content ?? "";
        Markup.Text = initialMarkup;
        if (!textOnly && original is { Id: < 0 }) Notice.Text = presentation.Text("SaveSessionEdit");
        Opened += (_, _) => Editor.Focus(FocusState.Programmatic);
        UpdateEditor();
    }

    public async Task<ClipboardEntry?> EditAsync() => await ShowAsync() == ContentDialogResult.Primary ? draft : null;

    private void TypeChanged(object sender, SelectionChangedEventArgs args) => UpdateEditor();

    private void UpdateEditor()
    {
        if (Editor is null || Markup is null || Browse is null) return;
        Markup.Visibility = Chosen == ClipboardContentType.RichText ? Visibility.Visible : Visibility.Collapsed;
        Browse.Visibility = Chosen is ClipboardContentType.File or ClipboardContentType.Video or ClipboardContentType.Image
            ? Visibility.Visible : Visibility.Collapsed;
        bool code = Chosen == ClipboardContentType.Code;
        Editor.FontFamily = code ? new FontFamily("Consolas") : FontFamily;
        Editor.TextWrapping = code ? TextWrapping.NoWrap : TextWrapping.Wrap;
        ScrollViewer.SetHorizontalScrollBarVisibility(Editor, code ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled);
        UpdateSave();
    }

    private void ContentChanged(object sender, TextChangedEventArgs args) => UpdateSave();

    private void UpdateSave() => IsPrimaryButtonEnabled = Editor.Text.Length != 0 || Chosen == ClipboardContentType.RichText;

    private async void BrowseFiles(object sender, RoutedEventArgs args)
    {
        try
        {
            Browse.IsEnabled = false;
            var picker = new FileOpenPicker();
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(owner));
            foreach (string extension in Chosen == ClipboardContentType.Image
                ? new[] { ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp" } : ["*"])
                picker.FileTypeFilter.Add(extension);
            if (Chosen == ClipboardContentType.File)
            {
                var files = await picker.PickMultipleFilesAsync();
                if (files.Count != 0) Editor.Text = string.Join('\n', files.Select(file => file.Path));
            }
            else if (await picker.PickSingleFileAsync() is { } file) Editor.Text = file.Path;
        }
        catch (Exception error) { Notice.Text = error.Message; }
        finally { Browse.IsEnabled = true; }
    }

    private void SaveClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        var result = ManualClipDraft.Create(original, Chosen, Editor.Text, Markup.Text, initialMarkup);
        if (result.ErrorKey is { } key)
        {
            args.Cancel = true;
            Notice.Text = presentation.Text(key);
            return;
        }
        draft = result.Entry;
    }
}

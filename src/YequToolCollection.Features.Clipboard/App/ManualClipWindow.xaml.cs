using System.IO;
using System.Windows;
using System.Windows.Controls;
using YequToolCollection.Features.Clipboard.Core;
using FileDialog = Microsoft.Win32.OpenFileDialog;

namespace YequToolCollection.Features.Clipboard.App;

public partial class ManualClipWindow : Window
{
    private readonly ClipboardEntry? original;
    private readonly string initialMarkup;
    internal ClipboardEntry? Draft { get; private set; }

    internal ManualClipWindow(ClipboardEntry? entry = null, bool textOnly = false)
    {
        original = entry;
        initialMarkup = entry?.HtmlContent is { } stored ? RichClipboardFormats.Unpack(stored).Html : "";
        InitializeComponent();
        Title = entry is null ? Presentation.Text("NewClip", "New clip") : Presentation.Text("EditClip", "Edit clip");
        TypeLabel.Content = Presentation.Text("ClipType", "Type");
        Browse.Content = Presentation.Text("Browse", "Browse…");
        System.Windows.Automation.AutomationProperties.SetName(Editor, Presentation.Text("ClipContent", "Clip content"));
        Kind.ItemsSource = new[] { new TypeOption(null, Presentation.Text("Automatic", "Automatic")) }
            .Concat(Enum.GetValues<ClipboardContentType>().Where(type => !textOnly || type.IsText())
                .Select(type => new TypeOption(type, Presentation.Text(type.ToString()))))
            .ToArray();
        Kind.SelectedIndex = entry is null ? 0 : (int)entry.ContentType + 1;
        Editor.Text = entry?.Content ?? "";
        Markup.Text = initialMarkup;
        if (!textOnly && entry is { Id: < 0 })
        {
            string message = Presentation.Text("SaveSessionEdit", "Saving changes adds this session clip to saved history.");
            Notice.Text = Notice.Text.Length == 0 ? message : string.Concat(Notice.Text, "\n", message);
        }
        Loaded += (_, _) => Editor.Focus();
    }

    private sealed record TypeOption(ClipboardContentType? Type, string Label)
    {
        public override string ToString() => Label;
    }
    private ClipboardContentType? Chosen => (Kind.SelectedItem as TypeOption)?.Type;

    private void TypeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Editor is null)
            return;
        bool rich = Chosen == ClipboardContentType.RichText;
        MarkupLabel.Visibility = Markup.Visibility = rich ? Visibility.Visible : Visibility.Collapsed;
        Browse.Visibility = Chosen is ClipboardContentType.File or ClipboardContentType.Video or ClipboardContentType.Image
            ? Visibility.Visible : Visibility.Collapsed;
        Editor.FontFamily = Chosen == ClipboardContentType.Code ? new("Consolas") : FontFamily;
        Editor.TextWrapping = Chosen == ClipboardContentType.Code ? TextWrapping.NoWrap : TextWrapping.Wrap;
        Editor.HorizontalScrollBarVisibility = Chosen == ClipboardContentType.Code ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
        UpdateSaveButton();
    }

    private void ContentChanged(object sender, TextChangedEventArgs e) => UpdateSaveButton();

    private void UpdateSaveButton()
    {
        if (Save is not null)
            Save.IsEnabled = Editor.Text.Length != 0 || Chosen == ClipboardContentType.RichText;
    }

    private void BrowseFiles(object sender, RoutedEventArgs e)
    {
        var picker = new FileDialog
        {
            Multiselect = Chosen == ClipboardContentType.File, CheckFileExists = true,
            Filter = Chosen == ClipboardContentType.Image
                ? $"{Presentation.Text("Image")}|*.png;*.jpg;*.jpeg;*.gif;*.bmp;*.webp"
                : $"{Presentation.Text("AllFiles")}|*.*"
        };
        if (picker.ShowDialog(this) == true)
            Editor.Text = string.Join("\n", picker.FileNames);
    }

    private void SaveClick(object sender, RoutedEventArgs e) => Accept();
    private void Accept()
    {
        string content = Editor.Text;
        var type = Chosen ?? ContentPolicy.ClassifyText(content);
        bool external = type is ClipboardContentType.File or ClipboardContentType.Video or ClipboardContentType.Image;
        string? html = null;
        if (type == ClipboardContentType.RichText)
        {
            html = Markup.Text != initialMarkup ? Markup.Text
                : content == original?.Content ? original.HtmlContent
                : original?.HtmlContent is null ? null
                : $"<pre>{System.Net.WebUtility.HtmlEncode(content)}</pre>";
            if (content.Length == 0 && !string.IsNullOrWhiteSpace(html))
                content = ContentPolicy.HtmlText(html);
        }
        if (content.Length == 0 && string.IsNullOrWhiteSpace(html))
        {
            Notice.Text = Presentation.Text("ClipContentRequired", "Enter clip content.");
            return;
        }
        if (external && (original?.Content != content || original.ContentType != type))
        {
            var paths = ContentPolicy.NormalizeLineEndings(content).Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (paths.Length == 0 || (type != ClipboardContentType.File && paths.Length != 1) ||
                paths.Any(path => !Path.IsPathFullyQualified(path) ||
                    (!File.Exists(path) && (type != ClipboardContentType.File || !Directory.Exists(path)))))
            {
                Notice.Text = Presentation.Text("ClipPathRequired", "Enter existing absolute paths, one per line.");
                return;
            }
            content = string.Join("\n", paths);
        }
        else if (external)
            external = original!.IsExternal;
        Draft = new ClipboardEntry { ContentType = type, Content = content, HtmlContent = html, IsExternal = external };
        DialogResult = true;
    }
}

using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using YequToolCollection.Features.Clipboard.Core;

namespace YequToolCollection.Features.Clipboard.App;

internal sealed class CompactPreviewWindow : Window
{
    private readonly ContentControl body = new()
    {
        HorizontalContentAlignment = System.Windows.HorizontalAlignment.Stretch,
        VerticalContentAlignment = VerticalAlignment.Stretch
    };

    private MediaElement? video;
    private System.Windows.Threading.DispatcherTimer? frameTimer;

    public CompactPreviewWindow(Window owner)
    {
        Owner = owner;
        ShowActivated = false;
        ShowInTaskbar = false;
        Focusable = false;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        Width = 390;
        Height = 255;
        SizeToContent = SizeToContent.WidthAndHeight;
        MaxWidth = 680;
        MaxHeight = 520;
        Title = Presentation.Text("Preview");
        SetResourceReference(StyleProperty, "ShellWindow");
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        const int extendedStyle = -20, noActivate = 0x08000000;
        SetWindowLong(hwnd, extendedStyle, GetWindowLong(hwnd, extendedStyle) | noActivate);
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(nint hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong(nint hwnd, int index, int value);

    public void Present(ClipboardEntry entry)
    {
        var panel = new DockPanel { Margin = new Thickness(12) };
        var header = new TextBlock
        {
            Text = string.Join("   ", new[]
            {
                Presentation.Text(entry.ContentType.ToString()), entry.SourceApp,
                new ClipTimeConverter().Convert(entry.Timestamp, typeof(string), null!, System.Globalization.CultureInfo.CurrentCulture) as string
            }.Where(value => !string.IsNullOrEmpty(value))),
            FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 7), TextTrimming = TextTrimming.CharacterEllipsis
        };
        DockPanel.SetDock(header, Dock.Top);
        panel.Children.Add(header);
        string tags = string.Join("   ", entry.Tags);
        int fileCount = entry.ContentType is ClipboardContentType.File or ClipboardContentType.Video
            ? entry.Content.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length : 0;
        string note = entry.Note.Trim().ReplaceLineEndings(" ");
        if (tags.Length != 0 || note.Length != 0 || fileCount > 0)
        {
            var metadata = new TextBlock
            {
                Text = string.Join("   ", new[] { tags, fileCount == 0 ? "" : $"{fileCount} files", note.Length == 0 ? "" : $"{Presentation.Text("Note")}  {note}" }
                    .Where(value => value.Length != 0)),
                Margin = new Thickness(0, 7, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis
            };
            metadata.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            DockPanel.SetDock(metadata, Dock.Bottom);
            panel.Children.Add(metadata);
        }

        var border = new Border { Child = panel, BorderThickness = new Thickness(1) };
        border.SetResourceReference(Border.BackgroundProperty, "Surface");
        border.SetResourceReference(Border.BorderBrushProperty, "Line");
        body.Content = new TextBlock { Text = Presentation.Text("Loading"), VerticalAlignment = VerticalAlignment.Center };
        panel.Children.Add(body);
        Content = border;
        new PopupPlacement(null).Arrange(this, "cursor");
        Show();
    }

    public void SetPreview(FrameworkElement preview) => body.Content = preview;

    public void SetVideoFrame(string files)
    {
        string? path = files.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(name => name.TrimEnd('\r'))
            .FirstOrDefault(name => Path.IsPathFullyQualified(name) && File.Exists(name));
        if (path is null)
        {
            ShowVideoMessage("Missing");
            return;
        }

        var player = video = new MediaElement
        {
            LoadedBehavior = MediaState.Manual, UnloadedBehavior = MediaState.Close,
            IsMuted = true, ScrubbingEnabled = true, Stretch = Stretch.Uniform, Width = 390, Height = 230,
            Source = new Uri(path)
        };
        frameTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
        frameTimer.Tick += (_, _) =>
        {
            frameTimer?.Stop();
            player.Pause();
        };
        player.MediaOpened += (_, _) =>
        {
            if (player.NaturalDuration.HasTimeSpan)
                player.Position = TimeSpan.FromMilliseconds(Math.Min(300, player.NaturalDuration.TimeSpan.TotalMilliseconds / 4));
            frameTimer?.Start();
        };
        player.MediaFailed += (_, _) =>
        {
            CloseVideo();
            ShowVideoMessage("Unavailable");
        };
        SetPreview(player);
        player.Play();
    }

    protected override void OnClosed(EventArgs e)
    {
        CloseVideo();
        base.OnClosed(e);
    }

    private void CloseVideo()
    {
        frameTimer?.Stop();
        frameTimer = null;
        video?.Close();
        video = null;
    }

    private void ShowVideoMessage(string key)
    {
        var message = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
        message.SetResourceReference(TextBlock.TextProperty, key);
        SetPreview(message);
    }
}

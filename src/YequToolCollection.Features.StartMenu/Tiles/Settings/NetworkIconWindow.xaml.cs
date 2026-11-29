using System.Windows;
using System.Windows.Input;
using WpfAnimatedGif;
using YequToolCollection.Features.StartMenu.Icons;

namespace YequToolCollection.Features.StartMenu.Tiles.Settings;

public partial class NetworkIconWindow : YequToolCollection.UI.ShellWindow
{
    public NetworkIconWindow(CustomIconStore iconStore, string sourceUrl = "")
    {
        _iconStore = iconStore;
        InitializeComponent();
        StartMenuPresentation.TrackEditors(this, UrlBox);
        UrlBox.Text = sourceUrl;
    }

    private readonly CustomIconStore _iconStore;

    public string IconPath { get; private set; } = string.Empty;
    public string SourceUrl => UrlBox.Text.Trim();

    private async void Download_Click(object sender, RoutedEventArgs e)
    {
        DownloadButton.IsEnabled = false;
        ConfirmButton.IsEnabled = false;
        SetPreview(string.Empty);
        StatusText.Text = StartMenuPresentation.Text(this, "DownloadingIcon");
        try
        {
            IconPath = await _iconStore.DownloadAsync(SourceUrl);
            ConfirmButton.IsEnabled = SetPreview(IconPath);
            StatusText.Text = ConfirmButton.IsEnabled ? StartMenuPresentation.Text(this, "TheIconIsCachedAndReadyToUse") : StartMenuPresentation.Text(this, "TheIconCannotBePreviewed");
        }
        catch (Exception exception)
        {
            IconPath = string.Empty;
            SetPreview(string.Empty);
            StatusText.Text = StartMenuPresentation.DescribeError(this, exception);
        }
        finally
        {
            DownloadButton.IsEnabled = true;
        }
    }

    private bool SetPreview(string path)
    {
        ImageBehavior.SetAnimatedSource(PreviewImage, null);
        PreviewImage.Source = null;

        if (path.EndsWith(".gif", StringComparison.OrdinalIgnoreCase))
        {
            var animatedSource = GifImageSourceConverter.Load(path);
            ImageBehavior.SetAnimatedSource(PreviewImage, animatedSource);
            return animatedSource is not null;
        }

        PreviewImage.Source = ShellIconLoader.LoadImage(path);
        return PreviewImage.Source is not null;
    }

    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(IconPath))
        {
            DialogResult = true;
        }
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
        {
            DragMove();
        }
    }
}
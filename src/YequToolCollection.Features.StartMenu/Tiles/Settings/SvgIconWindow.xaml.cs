using System.Windows;
using System.Windows.Input;
using YequToolCollection.Features.StartMenu.Icons;

namespace YequToolCollection.Features.StartMenu.Tiles.Settings;

public partial class SvgIconWindow : YequToolCollection.UI.ShellWindow
{
    public SvgIconWindow(CustomIconStore iconStore, string source = "")
    {
        _iconStore = iconStore;
        InitializeComponent();
        StartMenuPresentation.TrackEditors(this, SourceBox);
        SourceBox.Text = source;
        if (!string.IsNullOrWhiteSpace(source))
        {
            UpdatePreview();
        }
    }

    private readonly CustomIconStore _iconStore;

    public string IconPath { get; private set; } = string.Empty;
    public string Source => SourceBox.Text.Trim();

    private void Preview_Click(object sender, RoutedEventArgs e)
    {
        UpdatePreview();
    }

    private void UpdatePreview()
    {
        try
        {
            CustomIconStore.ValidateSvg(Source);
            PreviewImage.Source = SvgIconLoader.LoadText(Source)
                                  ?? throw new InvalidOperationException(StartMenuPresentation.Text(this, "TheSVGCouldNotBeRenderedCheckTheSource"));
            ConfirmButton.IsEnabled = true;
            StatusText.Text = StartMenuPresentation.Text(this, "TheSVGIsValidAndReadyToUse");
        }
        catch (Exception exception)
        {
            PreviewImage.Source = null;
            ConfirmButton.IsEnabled = false;
            StatusText.Text = StartMenuPresentation.DescribeError(this, exception);
        }
    }

    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            IconPath = _iconStore.SaveSvg(Source);
            DialogResult = true;
        }
        catch (Exception exception)
        {
            ConfirmButton.IsEnabled = false;
            StatusText.Text = StartMenuPresentation.DescribeError(this, exception);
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
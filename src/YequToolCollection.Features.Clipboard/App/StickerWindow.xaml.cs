using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.IO;
using YequToolCollection.Features.Clipboard.Core;
using YequToolCollection.Features.Clipboard.Infrastructure;
using System.Windows.Media.Imaging;
using SaveDialog = Microsoft.Win32.SaveFileDialog;

namespace YequToolCollection.Features.Clipboard.App;

public partial class StickerWindow : Window
{
    private readonly CancellationTokenSource lifetime = new();
    private readonly Win32ClipboardPort? clipboard;
    private System.Windows.Controls.Image? image;
    private ScrollViewer? imageViewport;
    private int angle;
    private bool flipped;
    private System.Windows.Controls.TextBox? text;

    internal StickerWindow(ClipboardEntry entry, PreviewMedia media, Win32ClipboardPort? clipboard = null)
    {
        this.clipboard = clipboard;
        InitializeComponent();
        UpdatePin();
        Rotate.Content = Presentation.Text("StickerRotate", "Rotate");
        Flip.Content = Presentation.Text("StickerFlip", "Flip");
        Reset.Content = Presentation.Text("StickerResetZoom", "Reset");
        CopyImage.Content = Presentation.Text("Copy", "Copy");
        SaveImage.Content = Presentation.Text("SaveAs", "Save");
        System.Windows.Automation.AutomationProperties.SetName(Zoom, Presentation.Text("StickerZoom", "Zoom"));
        if (entry.ContentType == ClipboardContentType.Image)
            Loaded += async (_, _) => await SetImageAsync(entry, media);
        else
        {
            text = new System.Windows.Controls.TextBox
            {
                Text = entry.Content, TextWrapping = TextWrapping.Wrap, IsReadOnly = true,
                VerticalContentAlignment = VerticalAlignment.Top,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, BorderThickness = new Thickness(0)
            };
            Body.Content = text;
            ZoomBar.Visibility = Visibility.Visible;
            UpdateImage();
        }
    }

    private async Task SetImageAsync(ClipboardEntry entry, PreviewMedia media)
    {
        var token = lifetime.Token;
        try
        {
            var source = await media.ImageAsync(entry.Content, 1600, token);
            token.ThrowIfCancellationRequested();
            if (source is not null)
            {
                image = new System.Windows.Controls.Image { Source = source, Stretch = Stretch.Uniform,
                    HorizontalAlignment = System.Windows.HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                imageViewport = new ScrollViewer
                {
                    Content = image, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    HorizontalContentAlignment = System.Windows.HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center
                };
                imageViewport.SizeChanged += (_, _) => UpdateImage();
                Body.Content = imageViewport;
                Rotate.Visibility = Flip.Visibility = ZoomBar.Visibility = CopyImage.Visibility = SaveImage.Visibility = Visibility.Visible;
                UpdateImage();
                return;
            }
            ShowUnavailable();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            System.Diagnostics.Trace.TraceError("Sticker image failed: {0}", error.GetType().Name);
            if (!token.IsCancellationRequested)
                ShowUnavailable();
        }
    }

    private void TogglePinned(object sender, RoutedEventArgs e)
    {
        Topmost = !Topmost;
        UpdatePin();
    }

    private void UpdatePin() => PinWindow.Content = Topmost
        ? Presentation.Text("StickerUnpin", "Unpin window") : Presentation.Text("StickerPin", "Pin window");

    private void CloseClick(object sender, RoutedEventArgs e) => Close();

    private void RotateClick(object sender, RoutedEventArgs e)
    {
        angle = (angle + 90) % 360;
        (Width, Height) = (Height, Width);
        UpdateImage();
    }

    private void FlipClick(object sender, RoutedEventArgs e)
    {
        flipped = !flipped;
        UpdateImage();
    }

    private void ResetClick(object sender, RoutedEventArgs e) { Zoom.Value = 1; angle = 0; flipped = false; UpdateImage(); }
    private void ZoomChanged(object sender, RoutedPropertyChangedEventArgs<double> e) => UpdateImage();

    private void UpdateImage()
    {
        if (ZoomLevel is null)
            return;
        ZoomLevel.Text = $"{Zoom.Value:P0}";
        if (text is not null)
            text.FontSize = 13 * Zoom.Value;
        if (image?.Source is not System.Windows.Media.Imaging.BitmapSource source || imageViewport is null ||
            imageViewport.ActualWidth < 2 || imageViewport.ActualHeight < 2)
            return;
        bool rotated = angle is 90 or 270;
        double fit = Math.Min(imageViewport.ActualWidth / (rotated ? source.PixelHeight : source.PixelWidth),
            imageViewport.ActualHeight / (rotated ? source.PixelWidth : source.PixelHeight));
        image.Width = source.PixelWidth * fit * Zoom.Value;
        image.Height = source.PixelHeight * fit * Zoom.Value;
        image.LayoutTransform = new TransformGroup
        {
            Children = [new RotateTransform(angle), new ScaleTransform(flipped ? -1 : 1, 1)]
        };
    }

    private void ShowUnavailable()
    {
        var error = new TextBlock();
        error.SetResourceReference(TextBlock.TextProperty, "Unavailable");
        Body.Content = error;
    }

    private void HandleKey(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
            Close();
        else if (e.Key == Key.Space) { Topmost = !Topmost; UpdatePin(); e.Handled = true; }
        else if (e.Key == Key.R) { RotateClick(sender, e); e.Handled = true; }
        else if (e.Key is >= Key.D1 and <= Key.D4 or >= Key.NumPad1 and <= Key.NumPad4)
        {
            int preset = e.Key >= Key.NumPad1 ? (int)e.Key - (int)Key.NumPad1 : (int)e.Key - (int)Key.D1;
            Opacity = 0.25 + preset * 0.25;
            e.Handled = true;
        }
        else if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control) { CopyClick(sender, e); e.Handled = true; }
        else if (e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control) { SaveClick(sender, e); e.Handled = true; }
    }

    private void HandleWheel(object sender, MouseWheelEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
            Opacity = Math.Clamp(Opacity + (e.Delta > 0 ? 0.05 : -0.05), 0.2, 1);
        else Zoom.Value = Math.Clamp(Zoom.Value + (e.Delta > 0 ? 0.1 : -0.1), Zoom.Minimum, Zoom.Maximum);
        e.Handled = true;
    }

    private void HandleDoubleClick(object sender, MouseButtonEventArgs e)
    { if (e.ChangedButton == MouseButton.Left && e.ClickCount == 2) Close(); }

    private async void CopyClick(object sender, RoutedEventArgs e)
    {
        if (clipboard is null || image?.Source is not BitmapSource bitmap)
            return;
        var token = lifetime.Token;
        try
        {
            var png = await Task.Run(() =>
            {
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var stream = new MemoryStream();
                encoder.Save(stream);
                return stream.ToArray();
            }, token);
            await clipboard.WriteUserCopyAsync(new(0, Image: png), token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { System.Diagnostics.Trace.TraceError("Sticker copy failed: {0}", error.GetType().Name); }
    }

    private async void SaveClick(object sender, RoutedEventArgs e)
    {
        if (image?.Source is not System.Windows.Media.Imaging.BitmapSource bitmap) return;
        var dialog = new SaveDialog { AddExtension = true, DefaultExt = ".png", Filter = "PNG|*.png|JPEG|*.jpg", FileName = "sticker.png" };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            await Task.Run(() =>
            {
                var encoder = dialog.FileName.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)
                    ? (System.Windows.Media.Imaging.BitmapEncoder)new System.Windows.Media.Imaging.JpegBitmapEncoder()
                    : new System.Windows.Media.Imaging.PngBitmapEncoder();
                encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
                using var stream = File.Create(dialog.FileName);
                encoder.Save(stream);
            }, lifetime.Token);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { System.Diagnostics.Trace.TraceError("Sticker save failed: {0}", error.GetType().Name); }
    }

    protected override void OnClosed(EventArgs e)
    {
        lifetime.Cancel();
        lifetime.Dispose();
        base.OnClosed(e);
    }
}

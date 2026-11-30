using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;
using Windows.UI.Core;
using Windows.UI;
using YequToolCollection.Features.Screenshot.Annotation;
using YequToolCollection.Features.Screenshot.Models;
using YequToolCollection.Features.Screenshot.Ocr;
using YequToolCollection.Features.Screenshot.Translation;
using YequToolCollection.UI;
using EditMark = YequToolCollection.Features.Screenshot.Models.Annotation;
using Point = Windows.Foundation.Point;

namespace YequToolCollection.UIHost;

internal sealed partial class ScreenshotEditorWindow : Window
{
    private static readonly HttpClient Http = new();
    private readonly Presentation text;
    private readonly ScreenshotSettings settings;
    private readonly CancellationTokenSource lifetime = new();
    private readonly Grid root = new() { IsTabStop = true };
    private readonly StackPanel bar = new() { Orientation = Orientation.Horizontal, Spacing = 2 };
    private readonly ScrollViewer actionRow;
    private readonly Grid surface = new();
    private readonly Image picture = new() { Stretch = Stretch.Fill };
    private readonly Canvas overlay = new() { IsHitTestVisible = false };
    private readonly ComboBox width = new() { ItemsSource = ScreenshotEditorPreferences.ThicknessOptions };
    private AnnotationTool? Tool;
    private bool selecting;
    private AnnotationSelection? selection;
    private readonly TextBox words = new() { MinWidth = 100 };
    private readonly ColorPicker color = new() { IsAlphaEnabled = false };
    private readonly TextBox output = new() { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
        MaxHeight = 140, Visibility = Visibility.Collapsed };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly List<PixelPoint> points = [];
    private readonly Button undo, redo, compare;
    private AnnotationDocument document;
    private CaptureResult capture;
    private TranslationResult? translation;
    private bool translated, closed, busy;
    private uint? pointer;
    private Shape? guide;

    public ScreenshotEditorWindow(CaptureResult capture, ScreenshotSettings settings, Presentation text,
        ScreenshotPins pins, ScreenshotEditorPreferences preferences,
        Action<Func<ScreenshotEditorPreferences, ScreenshotEditorPreferences>> updatePreferences)
    {
        this.capture = capture;
        this.settings = settings;
        this.text = text;
        document = new(capture.Image);
        Title = T("Editor");
        text.ApplyTo(root);
        root.Style = (Style)Application.Current.Resources["YequOpaquePanelStyle"];
        root.RowDefinitions.Add(new() { Height = GridLength.Auto });
        root.RowDefinitions.Add(new() { Height = GridLength.Auto });
        root.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new() { Height = GridLength.Auto });
        root.RowDefinitions.Add(new() { Height = GridLength.Auto });

        undo = Command("Undo", Symbol.Undo, Undo, "Ctrl+Z");
        redo = Command("Redo", Symbol.Redo, Redo, "Ctrl+Y / Ctrl+Shift+Z");
        CommandAsync("CopyImage", Symbol.Copy, () => CopyAsync(CurrentImage()), "Ctrl+C");
        CommandAsync("Save", Symbol.Save, () => SaveAsync(CurrentImage()), "Ctrl+S");
        CommandAsync("Pin", Symbol.Pin, () => pins.AddAsync(this.capture with { Image = CurrentImage() }, lifetime.Token));
        CommandAsync("Ocr", Symbol.Font, async () =>
        {
            var result = await new WindowsOcrService().RecognizeAsync(CurrentImage(), settings.OcrLanguage, lifetime.Token);
            ShowText(result.Text);
        });
        CommandAsync("Translate", Symbol.World, TranslateAsync);
        compare = Command("Compare", Symbol.Switch, () => { translated = !translated; Refresh(); });
        CommandAsync("Qr", ToolIcon("M1,3 H2.5 V13 H1 Z M4,3 H5 V13 H4 Z M6.5,3 H9 V13 H6.5 Z M10.5,3 H11.5 V13 H10.5 Z M13,3 H15 V13 H13 Z"), async () =>
        {
            var results = await new ZxingQrCodeService().DecodeAsync(CurrentImage(), lifetime.Token);
            ShowText(string.Join(Environment.NewLine, results.Select(result => result.Text)));
        });
        CommandAsync("Scroll", Symbol.TwoPage, ScrollAsync);
        CommandAsync("Pins", Symbol.Library, () => pins.ChooseAsync(root.XamlRoot, lifetime.Token));
        actionRow = ScrollRow(bar, new Thickness(8, 4, 8, 2));
        Add(actionRow, 0);

        var options = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(8, 4, 8, 4) };
        var tools = BuildToolRow(preferences.LastTool, updatePreferences);
        width.Header = T("Thickness");
        width.SelectedItem = preferences.LastThickness;
        width.SelectionChanged += (_, _) =>
        {
            if (width.SelectedItem is int thickness)
                updatePreferences(current => current with { LastThickness = thickness });
        };
        words.Header = T("Text");
        var inkColor = preferences.LastColor;
        color.Color = Color.FromArgb(inkColor.A, inkColor.R, inkColor.G, inkColor.B);
        var sample = new Rectangle { Width = 18, Height = 18, Fill = new SolidColorBrush(color.Color) };
        color.ColorChanged += (_, e) =>
        {
            var ink = e.NewColor;
            sample.Fill = new SolidColorBrush(ink);
            updatePreferences(current => current with { LastColor = new(ink.B, ink.G, ink.R, ink.A) });
        };
        var palette = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        foreach (var ink in new[] { Colors.Red, Colors.Orange, Colors.Yellow, Colors.LimeGreen, Colors.DodgerBlue,
            Colors.Purple, Colors.White, Colors.Black })
        {
            var choice = new Button { Width = 28, Height = 28, Background = new SolidColorBrush(ink) };
            AutomationProperties.SetName(choice, $"#{ink.R:X2}{ink.G:X2}{ink.B:X2}");
            choice.Click += (_, _) => color.Color = ink;
            palette.Children.Add(choice);
        }
        var swatch = new Button { Content = sample, VerticalAlignment = VerticalAlignment.Bottom,
            Flyout = new Flyout { Content = new StackPanel { Spacing = 8, Children = { palette, color } } } };
        ToolTipService.SetToolTip(swatch, T("Color"));
        AutomationProperties.SetName(swatch, T("Color"));
        var resize = new Button { Content = T("Resize"), VerticalAlignment = VerticalAlignment.Bottom };
        resize.Click += async (_, _) => await RunAsync(ResizeAsync);
        foreach (var control in new Control[] { width, swatch, words, resize }) options.Children.Add(control);
        Add(new StackPanel { Children = { tools, ScrollRow(options, new Thickness(0)) } }, 1);

        surface.Children.Add(picture);
        AutomationProperties.SetName(picture, T("Editor"));
        AutomationProperties.SetAutomationId(picture, "ScreenshotCanvas");
        surface.Children.Add(overlay);
        surface.Background = new SolidColorBrush(Colors.Transparent);
        surface.PointerPressed += Press;
        surface.PointerMoved += Move;
        surface.PointerReleased += Release;
        surface.PointerCaptureLost += (_, e) => { if (e.Pointer.PointerId == pointer) CancelStroke(); };
        surface.PointerCanceled += (_, e) => { if (e.Pointer.PointerId == pointer) CancelStroke(); };
        Add(new Viewbox { Child = surface, Stretch = Stretch.Uniform, Margin = new Thickness(8) }, 2);
        output.Header = T("Result");
        Add(output, 3);
        status.Margin = new Thickness(8, 2, 8, 4);
        Add(status, 4);
        var focusHost = new ContentControl
        {
            Content = root,
            IsTabStop = true,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch
        };
        Content = focusHost;
        focusHost.PreviewKeyDown += Shortcut;
        focusHost.Loaded += (_, _) =>
        {
            BringToForeground();
            focusHost.Focus(FocusState.Programmatic);
        };
        Activated += (_, args) =>
        {
            if (args.WindowActivationState != WindowActivationState.Deactivated)
                focusHost.Focus(FocusState.Programmatic);
        };
        var presenter = OverlappedPresenter.Create();
        presenter.IsAlwaysOnTop = true;
        AppWindow.SetPresenter(presenter);
        Closed += (_, _) =>
        {
            closed = true;
            lifetime.Cancel();
            if (!busy) lifetime.Dispose();
        };
        RestoreWindowSize(presenter, preferences, updatePreferences);
        Refresh();
    }

    public void Dismiss() { if (!closed) Close(); }
    public void Report(string message) { if (!closed) status.Text = message; }

    internal void BringToForeground()
    {
        if (closed) return;
        nint hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        if (hwnd == 0) return;
        BringWindowToTop(hwnd);
        SetForegroundWindow(hwnd);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", ExactSpelling = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint hWnd);

    [System.Runtime.InteropServices.DllImport("user32.dll", ExactSpelling = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool BringWindowToTop(nint hWnd);
    private string T(string key) => text.Text("Screenshot" + key);
    private async void Shortcut(object sender, KeyRoutedEventArgs e)
    {
        VirtualKeyModifiers modifiers = 0;
        if (Down(VirtualKey.Control)) modifiers |= VirtualKeyModifiers.Control;
        if (Down(VirtualKey.Shift)) modifiers |= VirtualKeyModifiers.Shift;
        if (Down(VirtualKey.Menu)) modifiers |= VirtualKeyModifiers.Menu;
        if (Down(VirtualKey.LeftWindows) || Down(VirtualKey.RightWindows)) modifiers |= VirtualKeyModifiers.Windows;
        if (ScreenshotEditorShortcuts.Resolve(e.Key, modifiers) is not { } command || busy) return;
        e.Handled = true;
        if (!e.KeyStatus.WasKeyDown)
            await RunAsync(() => ScreenshotEditorShortcuts.ExecuteAsync(command, CurrentImage, CopyAsync, SaveAsync,
                Undo, Redo, Dismiss));
    }

    private static bool Down(VirtualKey key) =>
        (InputKeyboardSource.GetKeyStateForCurrentThread(key) & CoreVirtualKeyStates.Down) != 0;

    private void Undo() { if (document.Undo()) Edited(); }
    private void Redo() { if (document.Redo()) Edited(); }
    private void Add(FrameworkElement child, int row) { Grid.SetRow(child, row); root.Children.Add(child); }
    private async Task RunAsync(Func<Task> action)
    {
        if (busy || closed) return;
        busy = true;
        root.IsHitTestVisible = false;
        actionRow.IsEnabled = false;
        try { CancelStroke(); Report(""); await action(); }
        catch (OperationCanceledException) { }
        catch (Exception error) { Report(error.Message); }
        finally
        {
            busy = false;
            if (closed) lifetime.Dispose();
            else { root.IsHitTestVisible = true; actionRow.IsEnabled = true; }
        }
    }

    private BgraImage CurrentImage() => translated && translation != null ? translation.Translated : document.Render();
    private void Refresh()
    {
        var image = CurrentImage();
        picture.Source = ScreenshotSession.Preview(image);
        surface.Width = image.Width;
        surface.Height = image.Height;
        undo.IsEnabled = document.CanUndo;
        redo.IsEnabled = document.CanRedo;
        compare.IsEnabled = translation != null;
    }

    private void Edited()
    {
        translation = null;
        translated = false;
        output.Visibility = Visibility.Collapsed;
        Refresh();
    }

    private PixelPoint Position(PointerRoutedEventArgs e)
    {
        var pos = e.GetCurrentPoint(surface).Position;
        int x = Math.Clamp((int)pos.X, 0, document.Width - 1), y = Math.Clamp((int)pos.Y, 0, document.Height - 1);
        if (Tool == AnnotationTool.Ellipse && points.Count > 0 && Down(VirtualKey.Shift))
        {
            var start = points[0];
            int side = Math.Min(Math.Abs(x - start.X), Math.Abs(y - start.Y));
            return new(start.X + Math.Sign(x - start.X) * side, start.Y + Math.Sign(y - start.Y) * side);
        }
        return new(x, y);
    }

    private void Press(object sender, PointerRoutedEventArgs e)
    {
        if (busy || pointer.HasValue || !e.GetCurrentPoint(surface).Properties.IsLeftButtonPressed) return;
        if (!surface.CapturePointer(e.Pointer)) return;
        pointer = e.Pointer.PointerId;
        if (translated) { translated = false; Refresh(); }
        overlay.Children.Clear();
        points.Add(Position(e));
        if (selecting)
        {
            selection = document.Select(points[0]);
            if (selection == null) { CancelStroke(); return; }
            guide = new Rectangle { Stroke = new SolidColorBrush(Colors.DodgerBlue), StrokeThickness = 2,
                StrokeDashArray = new DoubleCollection { 3, 2 }, Width = selection.Bounds.Width, Height = selection.Bounds.Height };
            Canvas.SetLeft(guide, selection.Bounds.X);
            Canvas.SetTop(guide, selection.Bounds.Y);
            overlay.Children.Add(guide);
            e.Handled = true;
            return;
        }
        guide = Tool switch
        {
            AnnotationTool.Ellipse => new Ellipse(),
            AnnotationTool.Pen or AnnotationTool.Highlighter or AnnotationTool.Line or AnnotationTool.Arrow => new Polyline(),
            _ => new Rectangle()
        };
        guide.Stroke = new SolidColorBrush(color.Color);
        guide.StrokeThickness = Tool == null ? 1 : (int)width.SelectedItem;
        guide.Opacity = Tool == AnnotationTool.Highlighter ? 0.4 : 0.85;
        overlay.Children.Add(guide);
        if (guide is Polyline path) path.Points.Add(new(points[0].X, points[0].Y));
        e.Handled = true;
    }

    private void Move(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerId != pointer || guide == null) return;
        var p = Position(e);
        var first = points[0];
        if (selection != null)
        {
            Canvas.SetLeft(guide, selection.Bounds.X + p.X - first.X);
            Canvas.SetTop(guide, selection.Bounds.Y + p.Y - first.Y);
            return;
        }
        if (points[^1] == p) return;
        if (Tool is not (AnnotationTool.Pen or AnnotationTool.Highlighter) && points.Count > 1) points.RemoveAt(1);
        points.Add(p);
        if (guide is Polyline path)
        {
            if (Tool is AnnotationTool.Line or AnnotationTool.Arrow && path.Points.Count > 1) path.Points.RemoveAt(1);
            path.Points.Add(new Point(p.X, p.Y));
        }
        else
        {
            Canvas.SetLeft(guide, Math.Min(p.X, first.X));
            Canvas.SetTop(guide, Math.Min(p.Y, first.Y));
            guide.Width = Math.Abs(p.X - first.X);
            guide.Height = Math.Abs(p.Y - first.Y);
        }
    }

    private void Release(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerId != pointer) return;
        var last = Position(e);
        var first = points[0];
        points.Add(last);
        bool keepSelection = false;
        try
        {
            if (selecting && selection != null)
            {
                document.Move(selection, last.X - first.X, last.Y - first.Y);
                Canvas.SetLeft(guide!, selection.Bounds.X + last.X - first.X);
                Canvas.SetTop(guide!, selection.Bounds.Y + last.Y - first.Y);
                keepSelection = true;
                if (first == last) return;
            }
            else if (Tool is { } selected)
            {
                var rgba = color.Color;
                if (selected == AnnotationTool.Text && string.IsNullOrWhiteSpace(words.Text)) { Report(T("EnterText")); return; }
                var stroke = selected == AnnotationTool.Text && first == last ? new[] { first } : points.ToArray();
                var step = document.Edits.OfType<EditMark>().Count(mark => mark.Tool == AnnotationTool.StepNumber) + 1;
                document.Apply(new EditMark(selected, stroke, new(rgba.B, rgba.G, rgba.R, rgba.A),
                    (int)width.SelectedItem, words.Text, step));
            }
            else document.Apply(new CropEdit(new(Math.Min(first.X, last.X), Math.Min(first.Y, last.Y),
                Math.Abs(first.X - last.X) + 1, Math.Abs(first.Y - last.Y) + 1)));
            Edited();
        }
        catch (Exception error) { Report(error.Message); }
        finally { CancelStroke(keepSelection); }
    }

    private void CancelStroke(bool keepSelection = false)
    {
        pointer = null;
        selection = null;
        points.Clear();
        if (!keepSelection) overlay.Children.Clear();
        guide = null;
        surface.ReleasePointerCaptures();
    }

    private async Task ResizeAsync()
    {
        NumberBox Dimension(string key, int value) => new() { Header = T(key), Value = value, Minimum = 1, Maximum = 32768 };
        var w = Dimension("Width", document.Width);
        var h = Dimension("Height", document.Height);
        var fields = new StackPanel { Spacing = 8 };
        fields.Children.Add(w);
        fields.Children.Add(h);
        var dialog = new ContentDialog { XamlRoot = root.XamlRoot, Title = T("Resize"), Content = fields,
            PrimaryButtonText = T("Resize"), CloseButtonText = T("Cancel") };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || closed) return;
        document.Apply(new ResizeEdit(checked((int)w.Value), checked((int)h.Value)), lifetime.Token);
        Edited();
    }

    private void ShowText(string value)
    {
        if (closed) return;
        output.Text = value;
        output.Visibility = string.IsNullOrWhiteSpace(value) ? Visibility.Collapsed : Visibility.Visible;
        Report(output.Visibility == Visibility.Collapsed ? T("NoText") : "");
    }

    private async Task TranslateAsync()
    {
        var image = document.Render();
        var ocr = await new WindowsOcrService().RecognizeAsync(image, settings.OcrLanguage, lifetime.Token);
        var key = await ScreenshotCredential.ReadAsync(settings.ProtectedApiKey);
        var service = new ImageTranslationService(Http, key, key);
        translation = await service.TranslateAsync(image, ocr, settings, lifetime.Token);
        if (closed) return;
        translated = translation.Blocks.Count > 0;
        Refresh();
        ShowText(translation.TranslatedText);
    }

    private async Task CopyAsync(BgraImage image)
    {
        await ScreenshotSession.ExportAsync(image, settings with { CopyToClipboard = true, SaveFolder = null }, lifetime.Token);
        Report(T("Copied"));
    }

    private async Task<bool> SaveAsync(BgraImage image)
    {
        if (!string.IsNullOrWhiteSpace(settings.SaveFolder))
        {
            await ScreenshotSession.ExportAsync(image, settings with { CopyToClipboard = false }, lifetime.Token);
            Report(settings.SaveFolder);
            return true;
        }
        var picker = new FileSavePicker { SuggestedFileName = $"Screenshot-{DateTime.Now:yyyyMMdd-HHmmss}",
            SuggestedStartLocation = PickerLocationId.PicturesLibrary };
        picker.FileTypeChoices.Add("PNG", new[] { ".png" });
        picker.FileTypeChoices.Add("JPEG", new[] { ".jpg" });
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        if (await picker.PickSaveFileAsync() is not { } file || closed) return false;
        using var transaction = await file.OpenTransactedWriteAsync();
        transaction.Stream.Size = 0;
        await ScreenshotSession.EncodeAsync(image, transaction.Stream,
            file.FileType.Equals(".jpg", StringComparison.OrdinalIgnoreCase) ? BitmapEncoder.JpegEncoderId : BitmapEncoder.PngEncoderId);
        await transaction.CommitAsync();
        Report(file.Path);
        return true;
    }

    private async Task ScrollAsync()
    {
        AppWindow.Hide();
        try
        {
            var request = new CaptureRequest(CaptureMode.Scrolling, null, TimeSpan.Zero, Region: capture.DesktopBounds);
            var viewport = await new Features.Screenshot.Capture.NativeScreenCaptureService().CaptureAsync(request, lifetime.Token);
            var next = await ScreenshotScrollWindow.CaptureAsync(viewport, text, lifetime.Token);
            if (closed) return;
            capture = next;
            document = new(next.Image);
            Edited();
        }
        finally { if (!closed) Activate(); }
    }
}

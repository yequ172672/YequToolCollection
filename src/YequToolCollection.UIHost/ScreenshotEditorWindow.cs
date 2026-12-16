using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.ApplicationModel.DataTransfer;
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
    private readonly ContentControl focusHost = new()
    {
        IsTabStop = true,
        HorizontalContentAlignment = HorizontalAlignment.Stretch,
        VerticalContentAlignment = VerticalAlignment.Stretch
    };
    private readonly StackPanel bar = new() { Orientation = Orientation.Horizontal, Spacing = 2 };
    private readonly ScrollViewer actionRow;
    private readonly CanvasSurface surface = new();
    private readonly Image picture = new() { Stretch = Stretch.Fill };
    private readonly Canvas overlay = new() { IsHitTestVisible = false };
    private readonly Canvas loupeLayer = new() { IsHitTestVisible = false };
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
    private readonly ToggleButton pickColor;
    private readonly Func<PixelRect, string?>? startRegionRecording;
    private AnnotationDocument document;
    private CaptureResult capture;
    private TranslationResult? translation;
    private bool translated, closed, busy, pickingColor;
    private uint? pointer;
    private Shape? guide;
    private Border? colorLoupe;
    private WriteableBitmap? loupeBitmap;
    private Border? loupeSwatch;
    private TextBlock? loupeHex, loupeCoords;

    public ScreenshotEditorWindow(CaptureResult capture, ScreenshotSettings settings, Presentation text,
        ScreenshotPins pins, ScreenshotEditorPreferences preferences,
        Action<Func<ScreenshotEditorPreferences, ScreenshotEditorPreferences>> updatePreferences,
        Func<PixelRect, string?>? startRegionRecording = null)
    {
        this.capture = capture;
        this.settings = settings;
        this.text = text;
        this.startRegionRecording = startRegionRecording;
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
        pickColor = CommandToggle("PickColor",
            ToolIcon("M13.5,1.5 L14.5,2.5 A1.4,1.4 0 0 1 14.5,4.5 L12.3,6.7 L13.4,7.8 L12.3,8.9 L10.8,7.4 L5.2,13 L2.6,13.7 L1.5,14.8 L0.8,14.1 L1.9,13 L2.6,10.4 L8.2,4.8 L6.7,3.3 L7.8,2.2 L8.9,3.3 L11.1,1.1 A1.4,1.4 0 0 1 13.5,1.5 Z M4.1,11.1 L3.7,12.3 L4.9,11.9 L9.8,7 L9,6.2 Z"),
            SetColorPicker, "I");
        if (startRegionRecording != null)
        {
            var recIcon = new FontIcon { Glyph = "\uE7C8", FontSize = 15, Foreground = new SolidColorBrush(Color.FromArgb(255, 232, 56, 79)) };
            Command("RecordRegion", recIcon, RecordRegion);
        }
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
        surface.PointerExited += ExitSurface;
        surface.PointerCaptureLost += (_, e) => { if (e.Pointer.PointerId == pointer) CancelStroke(); };
        surface.PointerCanceled += (_, e) => { if (e.Pointer.PointerId == pointer) CancelStroke(); };
        var canvasHost = new Grid { Children = { new Viewbox { Child = surface, Stretch = Stretch.Uniform, Margin = new Thickness(8) }, loupeLayer } };
        Add(canvasHost, 2);
        output.Header = T("Result");
        Add(output, 3);
        status.Margin = new Thickness(8, 2, 8, 4);
        Add(status, 4);
        focusHost.Content = root;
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
        var detachPlacement = RestoreWindowSize(presenter, preferences, updatePreferences);
        Closed += (_, _) =>
        {
            closed = true;
            detachPlacement();
            surface.PointerPressed -= Press;
            surface.PointerMoved -= Move;
            surface.PointerReleased -= Release;
            surface.PointerExited -= ExitSurface;
            focusHost.PreviewKeyDown -= Shortcut;
            loupeLayer.Children.Clear();
            picture.Source = null;
            overlay.Children.Clear();
            Content = null;
            translation = null;
            document = null!;
            capture = null!;
            lifetime.Cancel();
            if (!busy) lifetime.Dispose();
            MemoryTrim.Schedule(force: true);
        };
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
        if (pickingColor && e.Key == VirtualKey.Escape && modifiers == VirtualKeyModifiers.None)
        {
            e.Handled = true;
            if (!e.KeyStatus.WasKeyDown)
            {
                SetColorPicker(false);
                Report("");
            }
            return;
        }
        var focusedElement = FocusManager.GetFocusedElement(root.XamlRoot);
        var focusedText = focusedElement as TextBox;
        bool textFocused = focusedText is not null || focusedElement is RichEditBox or PasswordBox;
        bool textReadOnly = focusedText?.IsReadOnly == true;
        if (e.Key == VirtualKey.I && modifiers == VirtualKeyModifiers.None && !busy && !textFocused)
        {
            e.Handled = true;
            if (!e.KeyStatus.WasKeyDown) SetColorPicker(!pickingColor);
            return;
        }
        if (ReferenceEquals(focusedText, output) && e.Key == VirtualKey.C && modifiers == VirtualKeyModifiers.Control &&
            !busy && output.SelectionLength == 0 && !string.IsNullOrEmpty(output.Text))
        {
            e.Handled = true;
            if (!e.KeyStatus.WasKeyDown)
            {
                var data = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
                data.SetText(output.Text);
                Clipboard.SetContent(data);
                Clipboard.Flush();
                Report(T("Copied"));
            }
            return;
        }
        if (ScreenshotEditorShortcuts.Resolve(e.Key, modifiers, textFocused, textReadOnly) is not { } command || busy) return;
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
    private BgraImage CurrentPreviewImage() => translated && translation != null ? translation.Translated : document.Current;
    private void Refresh()
    {
        var image = CurrentPreviewImage();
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
        if (e.GetCurrentPoint(surface).Properties.IsLeftButtonPressed)
            focusHost.Focus(FocusState.Programmatic);
        if (pickingColor)
        {
            if (busy) return;
            var props = e.GetCurrentPoint(surface).Properties;
            if (props.IsRightButtonPressed)
            {
                SetColorPicker(false);
                Report("");
                e.Handled = true;
                return;
            }
            if (props.IsLeftButtonPressed)
            {
                var p = Position(e);
                var sampled = SampleColor(p);
                string hex = $"#{sampled.R:X2}{sampled.G:X2}{sampled.B:X2}";
                var data = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
                data.SetText(hex);
                Clipboard.SetContent(data);
                Clipboard.Flush();
                SetColorPicker(false);
                Report(string.Format(T("ColorCopied"), hex));
                e.Handled = true;
            }
            return;
        }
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
        if (pickingColor)
        {
            UpdateColorLoupe(e);
            return;
        }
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

    private void RecordRegion()
    {
        if (startRegionRecording is null) return;
        SetColorPicker(false);
        var region = RecordingRegion.ResolveDesktopRegion(capture.DesktopBounds, document.Edits);
        if (startRegionRecording(region) is { } error)
        {
            Report(error);
            return;
        }
        Dismiss();
    }

    private void SetColorPicker(bool enabled)
    {
        if (closed) return;
        if (pickingColor == enabled && pickColor.IsChecked == enabled) return;
        pickingColor = enabled;
        pickColor.IsChecked = enabled;
        CancelStroke();
        surface.SetCursor(enabled ? InputSystemCursor.Create(InputSystemCursorShape.Cross) : null);
        if (!enabled)
        {
            if (colorLoupe != null) colorLoupe.Visibility = Visibility.Collapsed;
        }
        else
        {
            Report(T("PickColorHint"));
        }
    }

    private void ExitSurface(object sender, PointerRoutedEventArgs e)
    {
        if (colorLoupe != null) colorLoupe.Visibility = Visibility.Collapsed;
    }

    private PixelColor SampleColor(PixelPoint p)
    {
        var img = CurrentPreviewImage();
        int x = Math.Clamp(p.X, 0, img.Width - 1);
        int y = Math.Clamp(p.Y, 0, img.Height - 1);
        int offset = y * img.Stride + x * 4;
        return new PixelColor(img.Pixels[offset], img.Pixels[offset + 1], img.Pixels[offset + 2], img.Pixels[offset + 3]);
    }

    private void UpdateColorLoupe(PointerRoutedEventArgs e)
    {
        EnsureColorLoupe();
        var img = CurrentPreviewImage();
        var p = Position(e);
        var sampled = SampleColor(p);
        string hex = $"#{sampled.R:X2}{sampled.G:X2}{sampled.B:X2}";

        const int grid = 9;
        const int cell = 11;
        const int size = grid * cell;
        const int half = grid / 2;
        byte[] buffer = new byte[size * size * 4];

        for (int gy = 0; gy < grid; gy++)
        {
            int sy = p.Y + gy - half;
            for (int gx = 0; gx < grid; gx++)
            {
                int sx = p.X + gx - half;
                byte b = 24, g = 24, r = 24;
                if (sx >= 0 && sx < img.Width && sy >= 0 && sy < img.Height)
                {
                    int off = sy * img.Stride + sx * 4;
                    b = img.Pixels[off];
                    g = img.Pixels[off + 1];
                    r = img.Pixels[off + 2];
                }
                else if (((sx + sy) & 1) == 0)
                {
                    b = g = r = 38;
                }

                for (int cy = 0; cy < cell; cy++)
                {
                    int dstRow = (gy * cell + cy) * size * 4;
                    for (int cx = 0; cx < cell; cx++)
                    {
                        int dst = dstRow + (gx * cell + cx) * 4;
                        buffer[dst] = b;
                        buffer[dst + 1] = g;
                        buffer[dst + 2] = r;
                        buffer[dst + 3] = 255;
                    }
                }
            }
        }

        using (var stream = loupeBitmap!.PixelBuffer.AsStream())
        {
            stream.Write(buffer, 0, buffer.Length);
        }
        loupeBitmap.Invalidate();

        loupeSwatch!.Background = new SolidColorBrush(Color.FromArgb(255, sampled.R, sampled.G, sampled.B));
        loupeHex!.Text = hex;
        loupeCoords!.Text = $"{p.X}, {p.Y}";

        var hostPos = e.GetCurrentPoint(loupeLayer).Position;
        const double offsetPx = 18;
        const double loupeW = 114;
        const double loupeH = 148;
        double maxW = loupeLayer.ActualWidth > 0 ? loupeLayer.ActualWidth : 400;
        double maxH = loupeLayer.ActualHeight > 0 ? loupeLayer.ActualHeight : 400;
        double left = hostPos.X + offsetPx + loupeW > maxW ? Math.Max(4, hostPos.X - offsetPx - loupeW) : hostPos.X + offsetPx;
        double top = hostPos.Y + offsetPx + loupeH > maxH ? Math.Max(4, hostPos.Y - offsetPx - loupeH) : hostPos.Y + offsetPx;
        Canvas.SetLeft(colorLoupe!, left);
        Canvas.SetTop(colorLoupe!, top);
        colorLoupe!.Visibility = Visibility.Visible;
    }

    private void EnsureColorLoupe()
    {
        if (colorLoupe != null) return;
        loupeBitmap = new WriteableBitmap(99, 99);
        var previewImg = new Image { Width = 99, Height = 99, Stretch = Stretch.Fill, Source = loupeBitmap };
        var outerAim = new Rectangle
        {
            Width = 13, Height = 13,
            Stroke = new SolidColorBrush(Colors.White), StrokeThickness = 1.5,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        };
        var innerAim = new Rectangle
        {
            Width = 11, Height = 11,
            Stroke = new SolidColorBrush(Colors.Black), StrokeThickness = 1,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        };
        var previewGrid = new Grid
        {
            Width = 99, Height = 99, CornerRadius = new CornerRadius(4),
            Children = { previewImg, outerAim, innerAim }
        };

        loupeSwatch = new Border
        {
            Width = 18, Height = 18, CornerRadius = new CornerRadius(3),
            BorderThickness = new Thickness(1), BorderBrush = new SolidColorBrush(Color.FromArgb(160, 255, 255, 255))
        };
        loupeHex = new TextBlock
        {
            FontFamily = new FontFamily("Consolas"), FontSize = 12,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Colors.White)
        };
        loupeCoords = new TextBlock
        {
            FontSize = 10,
            Foreground = new SolidColorBrush(Color.FromArgb(200, 200, 200, 200))
        };
        var textCol = new StackPanel { Children = { loupeHex, loupeCoords } };
        var footer = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 6,
            Margin = new Thickness(0, 6, 0, 0),
            Children = { loupeSwatch, textCol }
        };

        colorLoupe = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(235, 24, 24, 28)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(110, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(6),
            Visibility = Visibility.Collapsed,
            Child = new StackPanel { Children = { previewGrid, footer } }
        };
        loupeLayer.Children.Add(colorLoupe);
    }

    private sealed class CanvasSurface : Grid
    {
        public void SetCursor(InputCursor? cursor) => ProtectedCursor = cursor;
    }
}

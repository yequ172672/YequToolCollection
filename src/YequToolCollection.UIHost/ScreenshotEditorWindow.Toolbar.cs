using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Markup;
using YequToolCollection.Features.Screenshot.Models;

namespace YequToolCollection.UIHost;

internal sealed partial class ScreenshotEditorWindow
{
    private Button Command(string key, Symbol icon, Action action, string? shortcut = null) =>
        CommandAsync(key, icon, () => { action(); return Task.CompletedTask; }, shortcut);

    private Button Command(string key, IconElement icon, Action action, string? shortcut = null) =>
        CommandAsync(key, icon, () => { action(); return Task.CompletedTask; }, shortcut);

    private Button CommandAsync(string key, Symbol icon, Func<Task> action, string? shortcut = null) =>
        CommandAsync(key, new SymbolIcon(icon), action, shortcut);

    private Button CommandAsync(string key, IconElement icon, Func<Task> action, string? shortcut = null)
    {
        var button = new Button();
        ConfigureIconButton(button, icon, T(key), "Screenshot" + key, shortcut);
        button.Click += async (_, _) => await RunAsync(action);
        bar.Children.Add(button);
        return button;
    }

    private ToggleButton CommandToggle(string key, IconElement icon, Action<bool> onChanged, string? shortcut = null)
    {
        var button = new ToggleButton();
        ConfigureIconButton(button, icon, T(key), "Screenshot" + key, shortcut);
        button.Click += (_, _) => onChanged(button.IsChecked == true);
        bar.Children.Add(button);
        return button;
    }

    private ScrollViewer BuildToolRow(string initialTool,
        Action<Func<ScreenshotEditorPreferences, ScreenshotEditorPreferences>> updatePreferences)
    {
        var tools = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        ToggleButton? selected = null;
        AddTool("SelectMove", "M2,1 L13,9 8,10 10,14 8,15 6,11 2,14 Z");
        AddTool(nameof(AnnotationTool.Rectangle), "F0 M1,2 H15 V14 H1 Z M2.5,3.5 H13.5 V12.5 H2.5 Z");
        AddTool(nameof(AnnotationTool.Ellipse), "F0 M8,2 A7,6 0 1 0 8,14 A7,6 0 1 0 8,2 Z M8,3.5 A5.5,4.5 0 1 0 8,12.5 A5.5,4.5 0 1 0 8,3.5 Z");
        AddTool(nameof(AnnotationTool.Arrow), "M1,13.9 L12.4,2.5 H8 V1 H15 V8 H13.5 V3.6 L2.1,15 Z");
        AddTool(nameof(AnnotationTool.Line), "M1,13.9 L13.9,1 15,2.1 2.1,15 Z");
        AddTool(nameof(AnnotationTool.Pen), "F0 M1,15 L2,10 11,1 Q12,0 13,1 L15,3 Q16,4 15,5 L6,14 Z M3,13 L5.5,12.5 12,6 10,4 3.5,10.5 Z M11,3 L13,5 14,4 12,2 Z");
        AddTool(nameof(AnnotationTool.Highlighter), "M2,15 H14 V13 H2 Z M3,12 V9 L10,2 Q11,1 12,2 L14,4 Q15,5 14,6 L8,12 Z");
        AddTool(nameof(AnnotationTool.Text), "M1,2 H15 V5 H13.5 V3.5 H8.75 V12.5 H11 V14 H5 V12.5 H7.25 V3.5 H2.5 V5 H1 Z");
        AddTool(nameof(AnnotationTool.StepNumber), "F0 M8,1 A7,7 0 1 0 8,15 A7,7 0 1 0 8,1 Z M8,2.5 A5.5,5.5 0 1 0 8,13.5 A5.5,5.5 0 1 0 8,2.5 Z M5.5,6 L7.5,4.5 H9 V11.5 H7.5 V6.25 L6.25,7.25 Z");
        AddTool(nameof(AnnotationTool.Mosaic), "M1,1 H5 V5 H1 Z M6,1 H10 V5 H6 Z M11,1 H15 V5 H11 Z M1,6 H5 V10 H1 Z M6,6 H10 V10 H6 Z M11,6 H15 V10 H11 Z M1,11 H5 V15 H1 Z M6,11 H10 V15 H6 Z M11,11 H15 V15 H11 Z");
        AddTool(nameof(AnnotationTool.Blur), "F0 M8,1 C10,4 13,7 13,10 A5,5 0 1 1 3,10 C3,7 6,4 8,1 Z M8,3.5 C6.5,6 4.5,8 4.5,10 A3.5,3.5 0 0 0 11.5,10 H8 Z");
        AddTool("Crop", "M3,1 H4.5 V11.5 H15 V13 H13 V15 H11.5 V13 H3 V4.5 H1 V3 H3 Z M6,3 H13 V10 H11.5 V4.5 H6 Z");
        return ScrollRow(tools, new Thickness(8, 0, 8, 0));

        void AddTool(string key, string path)
        {
            var button = new ToggleButton { IsChecked = key == initialTool };
            ConfigureIconButton(button, ToolIcon(path), T(key), "ScreenshotTool" + key);
            if (key == initialTool)
            {
                selected = button;
                SelectTool(key);
            }
            button.Checked += (_, _) =>
            {
                if (selected == button) return;
                CancelStroke();
                var previous = selected;
                selected = button;
                if (previous != null) previous.IsChecked = false;
                SelectTool(key);
                updatePreferences(current => current with { LastTool = key });
            };
            button.Unchecked += (_, _) =>
            {
                if (selected == button) button.IsChecked = true;
            };
            tools.Children.Add(button);
        }
    }

    private void SelectTool(string key)
    {
        Tool = Enum.TryParse<AnnotationTool>(key, out var kind) ? kind : null;
        selecting = key == "SelectMove";
        words.Visibility = Tool == AnnotationTool.Text ? Visibility.Visible : Visibility.Collapsed;
        width.IsEnabled = Tool != null;
    }

    private static PathIcon ToolIcon(string pathData) =>
        (PathIcon)XamlReader.Load(
            $"""
            <PathIcon xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                      Width="16" Height="16" IsHitTestVisible="False" Data="{pathData}" />
            """);

    private static void ConfigureIconButton(ButtonBase button, IconElement icon, string name, string id,
        string? shortcut = null)
    {
        button.Content = icon;
        button.Width = 34;
        button.Height = 32;
        button.Padding = new Thickness(0);
        button.HorizontalContentAlignment = HorizontalAlignment.Center;
        ToolTipService.SetToolTip(button, shortcut is null ? name : $"{name} ({shortcut})");
        AutomationProperties.SetAutomationId(button, id);
        AutomationProperties.SetName(button, name);
        if (shortcut is not null) AutomationProperties.SetAcceleratorKey(button, shortcut);
    }

    private static ScrollViewer ScrollRow(FrameworkElement content, Thickness margin) => new()
    {
        Content = content,
        Margin = margin,
        HorizontalScrollMode = ScrollMode.Enabled,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
        VerticalScrollMode = ScrollMode.Disabled
    };
}

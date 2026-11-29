using System.Windows;
using System.Windows.Controls;

namespace YequToolCollection.Features.Clipboard.App;

internal sealed class ChoiceDialog : Window
{
    private string? choice;

    private ChoiceDialog(Window? owner, string title, string message, string? details,
        IReadOnlyList<(string Label, string Value)> choices)
    {
        Style = (Style)FindResource("ShellWindow");
        SetResourceReference(TitleProperty, title);
        WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;
        Owner = owner;
        Width = 550;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = owner is null;
        var panel = new StackPanel { Margin = new Thickness(20) };
        var text = new TextBlock { TextWrapping = TextWrapping.Wrap };
        text.SetResourceReference(TextBlock.TextProperty, message);
        panel.Children.Add(text);
        if (details is not null)
        {
            var label = new TextBlock { Text = details, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 13, 0, 0) };
            label.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            panel.Children.Add(label);
        }

        var buttons = new WrapPanel { Margin = new Thickness(0, 16, 0, 0) };
        foreach (var (key, value) in choices)
        {
            var button = new System.Windows.Controls.Button { Margin = new Thickness(0, 0, 7, 5) };
            button.SetResourceReference(ContentControl.ContentProperty, key);
            button.Click += (_, _) => { choice = value; DialogResult = true; };
            buttons.Children.Add(button);
        }
        var cancel = new System.Windows.Controls.Button { IsCancel = true, Margin = new Thickness(0, 0, 0, 5) };
        cancel.SetResourceReference(ContentControl.ContentProperty, choices.Count == 0 ? "Close" : "Cancel");
        buttons.Children.Add(cancel);
        panel.Children.Add(buttons);
        Content = panel;
    }

    public static string? Choose(Window? owner, string title, string message, string? details,
        params (string Label, string Value)[] choices)
    {
        var dialog = new ChoiceDialog(owner is { IsVisible: true } ? owner : null, title, message, details, choices);
        return dialog.ShowDialog() == true ? dialog.choice : null;
    }
}

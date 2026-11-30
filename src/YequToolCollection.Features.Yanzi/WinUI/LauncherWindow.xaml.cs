using System.Diagnostics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using VirtualKey = Windows.System.VirtualKey;
using YequToolCollection.Features.Yanzi.Commands;

namespace YequToolCollection.Features.Yanzi.WinUI;

public sealed partial class LauncherWindow : Window
{
    private readonly YanziText text;
    private readonly Func<string, CancellationToken, Task<IReadOnlyList<SearchResult>>> search;
    private readonly Func<SearchResult, string, Task<string?>> execute;
    private readonly Action<string> navigate;
    private CancellationTokenSource? searchCancellation;
    private Task refresh = Task.CompletedTask;
    private Action? showStatus;
    private bool running;
    private bool closed;
    private bool composing;
    private bool committingComposition;
    private bool focusRequested;

    internal LauncherWindow(YanziText text, Func<string, CancellationToken, Task<IReadOnlyList<SearchResult>>> search,
        Func<SearchResult, string, Task<string?>> execute, Action<string> navigate)
    {
        (this.text, this.search, this.execute, this.navigate) = (text, search, execute, navigate);
        InitializeComponent();
        YanziWindowPlacement.ConfigurePopup(this);
        text.Attach(Root, Localize);
        Query.TextCompositionStarted += (_, _) => composing = true;
        Query.TextCompositionEnded += (_, _) =>
        {
            composing = false;
            // The key event that commits the composition must stay with the IME.
            committingComposition = true;
            DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => committingComposition = false);
            Refresh();
        };
        Root.Loaded += (_, _) =>
        {
            FocusQuery();
            Refresh();
        };
        Activated += (_, args) =>
        {
            if (args.WindowActivationState != WindowActivationState.Deactivated)
                FocusQuery();
        };
        Closed += (_, _) =>
        {
            closed = true;
            searchCancellation?.Cancel();
        };
    }

    internal void Show()
    {
        focusRequested = true;
        Activate();
        FocusQuery();
    }

    private void FocusQuery()
    {
        if (focusRequested && Root.IsLoaded && Query.Focus(FocusState.Programmatic))
            focusRequested = false;
    }

    private void Localize()
    {
        Title = text["Yanzi"];
        Query.PlaceholderText = text.Text("SearchHint");
        AutomationProperties.SetName(Query, text.Text("Search"));
        AutomationProperties.SetName(Results, text.Text("SearchResults"));
        PanelButton.Content = text.Text("Panel");
        ExtensionsButton.Content = text.Text("Extensions");
        SettingsButton.Content = text.Text("Settings");
        showStatus?.Invoke();
    }

    private void SetStatus(string? key = null, params object[] arguments)
    {
        showStatus = key is null ? null : () => Status.Text = text.Text(key, arguments);
        Status.Text = "";
        showStatus?.Invoke();
    }

    private void QueryChanged(object sender, TextChangedEventArgs e)
    {
        if (Root.IsLoaded)
            Refresh();
    }

    private void Refresh()
    {
        searchCancellation?.Cancel();
        Results.ItemsSource = null;
        SetStatus();
        if (!closed && !composing)
            refresh = RefreshAsync(Query.Text);
    }

    private async Task RefreshAsync(string query)
    {
        using var current = new CancellationTokenSource();
        searchCancellation = current;
        try
        {
            await Task.Delay(80, current.Token);
            var matches = await search(query, current.Token);
            current.Token.ThrowIfCancellationRequested();
            Results.ItemsSource = matches;
            Results.SelectedIndex = matches.Count > 0 ? 0 : -1;
            SetStatus(matches.Count == 0 ? "NoResults" : null);
        }
        catch (OperationCanceledException) when (current.IsCancellationRequested) { }
        catch (Exception exception)
        {
            Trace.TraceError(exception.ToString());
            if (!current.IsCancellationRequested)
                SetStatus("SearchFailed");
        }
        finally
        {
            if (ReferenceEquals(searchCancellation, current))
                searchCancellation = null;
        }
    }

    private async void QueryKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (composing || committingComposition)
            return;

        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            if (e.KeyStatus.WasKeyDown)
                return;
            var current = refresh;
            await current;
            if (!closed && !composing && ReferenceEquals(current, refresh) && Results.SelectedItem is SearchResult item)
                await ExecuteAsync(item);
        }
        else if (e.Key is VirtualKey.Up or VirtualKey.Down && Results.Items.Count > 0)
        {
            e.Handled = true;
            var direction = e.Key == VirtualKey.Down ? 1 : -1;
            Results.SelectedIndex = Math.Clamp(Results.SelectedIndex + direction, 0, Results.Items.Count - 1);
            Results.ScrollIntoView(Results.SelectedItem);
        }
    }

    private async void ResultClicked(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is SearchResult item)
            await ExecuteAsync(item);
    }

    private async Task ExecuteAsync(SearchResult result)
    {
        if (running || composing || searchCancellation is not null)
            return;
        if (result.Command.QueryTargetTemplate is not null && result.ResolveTarget() is null)
        {
            SetStatus("EnterQuery");
            return;
        }

        running = true;
        try
        {
            var output = await execute(result, Query.Text);
            if (closed)
                return;
            if (string.IsNullOrEmpty(output))
                Close();
            else
            {
                SetStatus();
                Status.Text = output;
            }
        }
        catch (Exception exception)
        {
            Trace.TraceError(exception.ToString());
            if (!closed)
                SetStatus("ActionFailed", result.Command.Title);
        }
        finally { running = false; }
    }

    private void RootKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape && !composing && !committingComposition)
        {
            e.Handled = true;
            Close();
        }
    }

    private void PanelClicked(object sender, RoutedEventArgs e) => Navigate("panel");
    private void ExtensionsClicked(object sender, RoutedEventArgs e) => Navigate("extensions");
    private void SettingsClicked(object sender, RoutedEventArgs e) => Navigate("settings");

    private void Navigate(string command)
    {
        Close();
        navigate(command);
    }
}

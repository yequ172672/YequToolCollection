using System.Collections.ObjectModel;
using System.ComponentModel;
using Microsoft.UI.Xaml;
using YequToolCollection.Features.StartMenu.Applications;

namespace YequToolCollection.Features.StartMenu.WinUI;

public sealed class StartMenuAppRow(AppEntry entry, string path, int depth, bool expanded) : INotifyPropertyChanged
{
    private bool isExpanded = expanded;
    public AppEntry Entry { get; } = entry;
    public string Path { get; } = path;
    public int Depth { get; } = depth;
    public bool Expanded
    {
        get => isExpanded;
        set
        {
            if (isExpanded == value) return;
            isExpanded = value;
            PropertyChanged?.Invoke(this, new(nameof(Glyph)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Name => Entry.Name;
    public Microsoft.UI.Xaml.Media.ImageSource? Icon => Entry.IsFolder ? null : StartMenuIconLoader.Load(Entry);
    public Visibility ChevronVisibility => Entry.IsFolder ? Visibility.Visible : Visibility.Collapsed;
    public Thickness Indent => new(Depth * 16, 0, 0, 0);
    public string Glyph => Entry.IsFolder ? Expanded ? "\uE70E" : "\uE76C" : "\uE7B8";
}

public sealed class StartMenuAppGroup(
    string key, IEnumerable<StartMenuAppRow> rows, string? section = null, string? expandLabel = null)
    : ObservableCollection<StartMenuAppRow>(rows)
{
    public string Key { get; } = key;
    public string? Section { get; } = section;
    private string? label = expandLabel;
    public string? ExpandLabel
    {
        get => label;
        set
        {
            label = value;
            OnPropertyChanged(new(nameof(ExpandLabel)));
            OnPropertyChanged(new(nameof(ExpandVisibility)));
        }
    }
    public Visibility ExpandVisibility => ExpandLabel == null ? Visibility.Collapsed : Visibility.Visible;
}

using Microsoft.UI.Xaml;
using YequToolCollection.Features.StartMenu.Applications;

namespace YequToolCollection.Features.StartMenu.WinUI;

public sealed record StartMenuAppRow(AppEntry Entry, string Path, int Depth, bool Expanded)
{
    public string Name => Entry.Name;
    public Microsoft.UI.Xaml.Media.ImageSource? Icon => Entry.IsFolder ? null : StartMenuIconLoader.Load(Entry);
    public Visibility ChevronVisibility => Entry.IsFolder ? Visibility.Visible : Visibility.Collapsed;
    public Thickness Indent => new(Depth * 16, 0, 0, 0);
    public string Glyph => Entry.IsFolder ? Expanded ? "\uE70E" : "\uE76C" : "\uE7B8";
}

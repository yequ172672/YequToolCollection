using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace YequToolCollection.Features.Clipboard.WinUI;

public sealed class TagWrapPanel : Panel
{
    protected override Size MeasureOverride(Size availableSize) => Layout(availableSize.Width, arrange: false);
    protected override Size ArrangeOverride(Size finalSize) => Layout(finalSize.Width, arrange: true);

    private Size Layout(double width, bool arrange)
    {
        double x = 0, y = 0, row = 0, used = 0;
        foreach (var child in Children)
        {
            if (!arrange) child.Measure(new Size(width, double.PositiveInfinity));
            var size = child.DesiredSize;
            if (x > 0 && x + size.Width > width) { y += row + 2; x = row = 0; }
            if (arrange) child.Arrange(new Rect(x, y, size.Width, size.Height));
            used = Math.Max(used, x + size.Width);
            x += size.Width + 4;
            row = Math.Max(row, size.Height);
        }
        return new Size(used, y + row);
    }
}

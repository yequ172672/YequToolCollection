using YequToolCollection.Features.Screenshot.Annotation.Imaging;
using YequToolCollection.Features.Screenshot.Models;
using System.Collections.Immutable;

namespace YequToolCollection.Features.Screenshot.Annotation;

// Coordinates are relative to the document as it existed when the edit was committed.
public sealed class AnnotationDocument
{
    private readonly BgraImage original;
    // Versions share the immutable edit list. Moving a mark replaces it in its original
    // layer, so subsequent marks, crops and resizes still render in the same order.
    private readonly List<ImmutableList<ImageEdit>> versions = [ImmutableList<ImageEdit>.Empty];
    private int cursor;
    private BgraImage current;

    public AnnotationDocument(BgraImage source)
    {
        ArgumentNullException.ThrowIfNull(source);
        current = original = BgraPixels.Copy(source);
    }

    public int Width => current.Width;
    public int Height => current.Height;
    public BgraImage Current => current;
    public bool CanUndo => cursor > 0;
    public bool CanRedo => cursor + 1 < versions.Count;
    public IReadOnlyList<ImageEdit> Edits => versions[cursor];

    public void Apply(ImageEdit edit, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(edit);
        cancellationToken.ThrowIfCancellationRequested();
        if (edit is Models.Annotation annotation)
            edit = annotation with { Points = Array.AsReadOnly(annotation.Points.ToArray()) };

        var next = ApplyTo(current, edit, cancellationToken);
        Commit(versions[cursor].Add(edit), next);
    }

    private void Commit(ImmutableList<ImageEdit> edits, BgraImage next)
    {
        if (CanRedo) versions.RemoveRange(cursor + 1, versions.Count - cursor - 1);
        versions.Add(edits);
        cursor++;
        current = next;
    }

    public bool Undo(CancellationToken cancellationToken = default)
    {
        if (!CanUndo) return false;
        cancellationToken.ThrowIfCancellationRequested();
        var next = Replay(versions[cursor - 1], cancellationToken);
        cursor--;
        current = next;
        return true;
    }

    public bool Redo(CancellationToken cancellationToken = default)
    {
        if (!CanRedo) return false;
        cancellationToken.ThrowIfCancellationRequested();
        current = Replay(versions[cursor + 1], cancellationToken);
        cursor++;
        return true;
    }

    public BgraImage Render() => BgraPixels.Copy(current);

    private BgraImage Replay(ImmutableList<ImageEdit> edits, CancellationToken token) =>
        edits.Aggregate(original, (image, edit) => ApplyTo(image, edit, token));

    public AnnotationSelection? Select(PixelPoint point) =>
        AnnotationSelection.HitTest(Edits, original.Width, original.Height, point);

    public void Move(AnnotationSelection selection, int dx, int dy)
    {
        var mark = (Models.Annotation)Edits[selection.Index];
        int x = (int)Math.Round(dx / selection.ScaleX), y = (int)Math.Round(dy / selection.ScaleY);
        if (x == 0 && y == 0) return;
        var moved = mark with { Points = Array.AsReadOnly(mark.Points.Select(p =>
            new PixelPoint(checked(p.X + x), checked(p.Y + y))).ToArray()) };
        var edits = versions[cursor].SetItem(selection.Index, moved);
        Commit(edits, Replay(edits, default));
    }

    private static BgraImage ApplyTo(BgraImage image, ImageEdit edit, CancellationToken token) => edit switch
    {
        Models.Annotation annotation => AnnotationRasterizer.Render(image, annotation, token),
        BlurEdit blur => AnnotationRasterizer.Render(image, blur, token),
        CropEdit crop => ImageTransforms.Crop(image, crop.Bounds, token),
        ResizeEdit resize => ImageTransforms.Resize(image, resize.Width, resize.Height, token),
        _ => throw new ArgumentException("Unknown image edit.", nameof(edit))
    };
}

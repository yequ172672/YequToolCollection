using System.Numerics;
using YequToolCollection.Features.Screenshot.Models;

namespace YequToolCollection.Features.Screenshot.Scrolling;

public enum ScrollFrameDisposition { Started, Extended, Duplicate, Revisited, Unaligned }

public readonly record struct ScrollFrameUpdate(ScrollFrameDisposition Disposition, int Displacement);

// A single session. Consumers can take independent snapshots after any accepted frame.
public sealed class ScrollingStitcher
{
    private const int SignatureSamples = 24;
    private const int CandidateCount = 16;
    private readonly bool vertical;
    private readonly LinkedList<BgraImage> strips = new();
    private BgraImage? previous;
    private RowSignature[]? previousSignature;
    private int start, end, position;

    public int Extent => end - start;

    public ScrollingStitcher(ScrollAxis axis)
    {
        if (!Enum.IsDefined(axis)) throw new ArgumentOutOfRangeException(nameof(axis));
        vertical = axis == ScrollAxis.Vertical;
    }

    public ScrollFrameUpdate AddFrame(BgraImage frame, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(frame);
        token.ThrowIfCancellationRequested();
        if (previous is null)
        {
            var copy = CopyStrip(frame, 0, Length(frame), token);
            var firstSignature = Sign(copy, token);
            previous = copy;
            previousSignature = firstSignature;
            strips.AddLast(copy);
            end = Length(copy);
            return new(ScrollFrameDisposition.Started, 0);
        }

        if (frame.Width != previous.Width || frame.Height != previous.Height)
            throw new ArgumentException("Scrolling frames must have identical dimensions.", nameof(frame));

        int length = Length(frame);
        if (EqualPixels(previous, frame, token))
            return new(ScrollFrameDisposition.Duplicate, 0);

        var signature = Sign(frame, token);
        var displacement = Align(previous, frame, previousSignature!, signature, token);
        if (displacement is null)
            return new(ScrollFrameDisposition.Unaligned, 0);
        if (displacement == 0)
            return new(ScrollFrameDisposition.Duplicate, 0);

        int next = checked(position + displacement.Value);
        int nextEnd = checked(next + length);
        int extent = checked(Math.Max(end, nextEnd) - Math.Min(start, next));
        _ = checked(extent * Across(frame) * 4);

        bool extended = next < start || nextEnd > end;
        var ownedFrame = CopyStrip(frame, 0, length, token);
        if (next < start)
        {
            var strip = CopyStrip(ownedFrame, 0, start - next, token);
            strips.AddFirst(strip);
            start = next;
        }
        else if (nextEnd > end)
        {
            var strip = CopyStrip(ownedFrame, end - next, nextEnd - end, token);
            strips.AddLast(strip);
        }

        // A frame that stays within the recorded extent still becomes the alignment reference.
        end = Math.Max(end, nextEnd);
        position = next;
        previous = ownedFrame;
        previousSignature = signature;
        return new(extended ? ScrollFrameDisposition.Extended : ScrollFrameDisposition.Revisited, displacement.Value);
    }

    public BgraImage GetImage(CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (previous is null) throw new InvalidOperationException("No scrolling frame was captured.");

        int length = end - start;
        int width = vertical ? previous.Width : length;
        int height = vertical ? length : previous.Height;
        int stride = checked(width * 4);
        var pixels = new byte[checked(stride * height)];
        int destination = 0;
        foreach (var strip in strips)
        {
            for (int y = 0; y < strip.Height; y++)
            {
                token.ThrowIfCancellationRequested();
                int offset = vertical ? (destination + y) * stride : y * stride + destination * 4;
                strip.Pixels.AsSpan(y * strip.Stride, strip.Width * 4).CopyTo(pixels.AsSpan(offset));
            }
            destination += Length(strip);
        }
        return new(pixels, width, height, stride, previous.DpiX, previous.DpiY);
    }

    private int Length(BgraImage image) => vertical ? image.Height : image.Width;
    private int Across(BgraImage image) => vertical ? image.Width : image.Height;

    private BgraImage CopyStrip(BgraImage image, int from, int length, CancellationToken token)
    {
        int width = vertical ? image.Width : length;
        int height = vertical ? length : image.Height;
        int stride = checked(width * 4);
        var pixels = new byte[checked(height * stride)];
        for (int y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            int offset = vertical ? (y + from) * image.Stride : y * image.Stride + from * 4;
            image.Pixels.AsSpan(offset, stride).CopyTo(pixels.AsSpan(y * stride));
        }
        return new(pixels, width, height, stride, image.DpiX, image.DpiY);
    }

    private static bool EqualPixels(BgraImage a, BgraImage b, CancellationToken token)
    {
        for (int y = 0; y < a.Height; y++)
        {
            token.ThrowIfCancellationRequested();
            if (!a.Pixels.AsSpan(y * a.Stride, a.Width * 4)
                .SequenceEqual(b.Pixels.AsSpan(y * b.Stride, b.Width * 4)))
                return false;
        }
        return true;
    }

    private int Offset(BgraImage image, int along, int across) =>
        vertical ? along * image.Stride + across * 4 : across * image.Stride + along * 4;

    private static int Luma(byte[] pixels, int i) =>
        (pixels[i] * 29 + pixels[i + 1] * 150 + pixels[i + 2] * 77) >> 8;

    private readonly record struct RowSignature(uint Hash, int Mean);

    private RowSignature[] Sign(BgraImage frame, CancellationToken token)
    {
        int width = Across(frame);
        int samples = Math.Min(width, SignatureSamples);
        var result = new RowSignature[Length(frame)];
        for (int row = 0; row < result.Length; row++)
        {
            token.ThrowIfCancellationRequested();
            uint hash = 0;
            int sum = 0, last = 0;
            for (int i = 0; i < samples; i++)
            {
                int left = (int)((long)i * width / samples);
                int right = (int)((long)(i + 1) * width / samples) - 1;
                int value = (Luma(frame.Pixels, Offset(frame, row, left))
                    + Luma(frame.Pixels, Offset(frame, row, left + (right - left) / 2))
                    + Luma(frame.Pixels, Offset(frame, row, right))) / 3;
                if (i > 0 && value > last + 2) hash |= 1u << (i - 1);
                last = value;
                sum += value;
            }
            result[row] = new(hash, sum / samples);
        }
        return result;
    }

    private int? Align(BgraImage a, BgraImage b, RowSignature[] first, RowSignature[] second,
        CancellationToken token)
    {
        int length = first.Length;
        int maxShift = length - Math.Max(2, (int)Math.Ceiling(length * 0.18));
        var candidates = new PriorityQueue<int, double>();
        for (int shift = -maxShift; shift <= maxShift; shift++)
        {
            token.ThrowIfCancellationRequested();
            int aStart = Math.Max(0, shift), bStart = Math.Max(0, -shift);
            int overlap = length - Math.Abs(shift);
            int samples = Math.Min(128, overlap);
            int sum = 0;
            for (int i = 0; i < samples; i++)
            {
                int row = (int)((long)i * overlap / samples);
                var left = first[aStart + row];
                var right = second[bStart + row];
                sum += 4 * BitOperations.PopCount(left.Hash ^ right.Hash) + Math.Abs(left.Mean - right.Mean);
            }
            double cost = (double)sum / samples + (1 - (double)overlap / length) * 2;
            candidates.Enqueue(shift, -cost);
            if (candidates.Count > CandidateCount) candidates.Dequeue();
        }

        // Check zero independently so a near-identical frame is never appended merely because
        // repetitive signatures crowded zero out of the shortlist.
        var duplicate = Compare(a, b, 0, token);
        if (duplicate.Sad <= 1.5 && NearDuplicate(a, b, token)) return 0;

        int best = 0;
        double bestCost = double.PositiveInfinity;
        double runnerUp = double.PositiveInfinity;
        foreach (var (shift, _) in candidates.UnorderedItems)
        {
            if (shift == 0) continue;
            var score = Compare(a, b, shift, token);
            if (score.Sad > 10 && (score.Sad > 24 || score.Correlation < 0.94)) continue;
            double cost = MatchCost(score) + (double)Math.Abs(shift) / length;
            if (cost < bestCost)
            {
                runnerUp = bestCost;
                bestCost = cost;
                best = shift;
            }
            else runnerUp = Math.Min(runnerUp, cost);
        }

        double stationaryCost = MatchCost(duplicate);
        if (best == 0 || bestCost + 0.45 >= runnerUp
            || bestCost + Math.Min(0.65, stationaryCost * 0.35) >= stationaryCost)
            return null;
        return best;
    }

    private static bool NearDuplicate(BgraImage a, BgraImage b, CancellationToken token)
    {
        // Average SAD alone classifies a sparse glyph moving over a blank page as noise.
        for (int y = 0; y < a.Height; y++)
        {
            token.ThrowIfCancellationRequested();
            var left = a.Pixels.AsSpan(y * a.Stride, a.Width * 4);
            var right = b.Pixels.AsSpan(y * b.Stride, b.Width * 4);
            for (int i = 0; i < left.Length; i++)
                if (Math.Abs(left[i] - right[i]) > 5) return false;
        }
        return true;
    }

    private static double MatchCost((double Sad, double Correlation) score) =>
        score.Sad + (1 - score.Correlation) * 12;

    private (double Sad, double Correlation) Compare(BgraImage a, BgraImage b, int shift,
        CancellationToken token)
    {
        int aStart = Math.Max(shift, 0), bStart = Math.Max(-shift, 0);
        int length = Length(a) - Math.Abs(shift);
        int width = Across(a);
        int rows = Math.Min(192, length), columns = Math.Min(64, width);
        double sumA = 0, sumB = 0, squareA = 0, squareB = 0, cross = 0, sad = 0;
        for (int row = 0; row < rows; row++)
        {
            token.ThrowIfCancellationRequested();
            int y = (int)((long)row * length / rows);
            for (int column = 0; column < columns; column++)
            {
                int x = (int)((long)column * width / columns);
                int ia = Offset(a, aStart + y, x), ib = Offset(b, bStart + y, x);
                int la = Luma(a.Pixels, ia), lb = Luma(b.Pixels, ib);
                sumA += la;
                sumB += lb;
                squareA += la * la;
                squareB += lb * lb;
                cross += la * lb;
                for (int channel = 0; channel < 3; channel++)
                    sad += Math.Abs(a.Pixels[ia + channel] - b.Pixels[ib + channel]);
            }
        }
        int n = rows * columns;
        double variance = (squareA - sumA * sumA / n) * (squareB - sumB * sumB / n);
        double correlation = variance > 0
            ? Math.Clamp((cross - sumA * sumB / n) / Math.Sqrt(variance), -1, 1)
            : sad == 0 ? 1 : 0;
        return (sad / (3 * n), correlation);
    }
}

namespace YequToolCollection.Features.Yanzi.Menus;

public static class RadialLayout
{
    public const int InnerCount = 8;
    public const int MiddleCount = 16;
    public const int OuterCount = 8;
    public const int SlotCount = InnerCount + MiddleCount + OuterCount;
    public const double InnerEdge = 100;
    public const double MiddleEdge = 165;
    public const double OuterEdge = 280;
    public const double DefaultDeadZone = 36;

    public static (double X, double Y) GetSlotCenter(int index)
    {
        if (index is < 0 or >= SlotCount)
            throw new ArgumentOutOfRangeException(nameof(index));

        var (offset, count, radius) = index switch
        {
            < InnerCount => (0, InnerCount, 68.0),
            < InnerCount + MiddleCount => (InnerCount, MiddleCount, 132.5),
            _ => (InnerCount + MiddleCount, OuterCount, 217.5)
        };
        var angle = (index - offset) * (2 * Math.PI / count) - Math.PI / 2;
        return (radius * Math.Cos(angle), radius * Math.Sin(angle));
    }

    public static int? HitTest(double x, double y, double deadZone = DefaultDeadZone, bool bounded = false)
    {
        if (!double.IsFinite(x) || !double.IsFinite(y))
            return null;

        var radius = double.Hypot(x, y);
        if (radius < deadZone || (bounded && radius > OuterEdge))
            return null;

        var (offset, count) = radius switch
        {
            > MiddleEdge => (InnerCount + MiddleCount, OuterCount),
            > InnerEdge => (InnerCount, MiddleCount),
            _ => (0, InnerCount)
        };
        var angle = Math.Atan2(y, x) + Math.PI / 2;
        var index = (int)Math.Round(angle * count / (2 * Math.PI));
        return offset + (index + count) % count;
    }
}

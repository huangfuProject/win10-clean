namespace Win10Clean.Core.Geometry;

/// <summary>
/// 同心圆图里的一块扇形。<see cref="Ring"/> 从 1 开始（最内圈），
/// <see cref="Start"/> 和 <see cref="Sweep"/> 都是“从 12 点方向开始、顺时针”的弧度。
/// </summary>
public readonly record struct RadialSlice(int Ring, double Start, double Sweep);

/// <summary>
/// 同心圆图的坐标换算：把鼠标位置换算成“第几圈、从 12 点方向顺时针多少弧度”。
/// 画图和命中用同一套角度定义，避免选中相邻的扇区。
/// </summary>
public static class RadialLayout
{
    public const double TwoPi = Math.PI * 2;

    /// <summary>第一块扇区的起始方向：正上方（12 点）。</summary>
    public const double StartAngle = -Math.PI / 2;

    private const double Tolerance = 1e-9;

    /// <summary>把任意弧度折算到 [0, 2π)。</summary>
    public static double Normalize(double angle)
    {
        var value = angle % TwoPi;
        return value < 0 ? value + TwoPi : value;
    }

    /// <summary>光标相对圆心的方向角，折算到“从 12 点方向顺时针”的 [0, 2π)。</summary>
    public static double AngleAt(double dx, double dy) => Normalize(Math.Atan2(dy, dx) - StartAngle);

    /// <summary>光标落在第几圈（从 1 开始）；落在圆心或圆外时返回 0。</summary>
    public static int RingAt(double dx, double dy, double innerRadius, double thickness, int rings)
    {
        if (thickness <= 0)
        {
            return 0;
        }

        var radius = Math.Sqrt((dx * dx) + (dy * dy));
        if (radius < innerRadius || radius > innerRadius + (rings * thickness))
        {
            return 0;
        }

        var ring = (int)((radius - innerRadius) / thickness) + 1;
        return Math.Min(ring, rings);
    }

    /// <summary>
    /// 角度是否落在某块扇区的弧段内。用左闭右开区间，正好落在分界线上的点归下一块，
    /// 这样两块相邻扇区不会同时命中。整圈的扇区永远命中。
    /// </summary>
    public static bool Contains(double angle, double start, double sweep) =>
        sweep >= TwoPi - Tolerance || Normalize(angle - start) < sweep;

    /// <summary>命中测试，返回扇区在列表里的下标；没有命中时返回 -1。</summary>
    public static int HitTest(
        double dx,
        double dy,
        double innerRadius,
        double thickness,
        int rings,
        IReadOnlyList<RadialSlice> slices)
    {
        var ring = RingAt(dx, dy, innerRadius, thickness, rings);
        if (ring == 0)
        {
            return -1;
        }

        var angle = AngleAt(dx, dy);
        for (var index = 0; index < slices.Count; index++)
        {
            var slice = slices[index];
            if (slice.Ring == ring && Contains(angle, slice.Start, slice.Sweep))
            {
                return index;
            }
        }

        return -1;
    }
}

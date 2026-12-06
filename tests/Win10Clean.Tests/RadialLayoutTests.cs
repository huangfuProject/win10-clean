using Win10Clean.Core.Geometry;

namespace Win10Clean.Tests;

/// <summary>同心圆图的角度换算。这里曾经把“从 12 点方向算的角”和“屏幕原生的角”混用，导致点中的是相邻扇区。</summary>
public sealed class RadialLayoutTests
{
    private const int Rings = 3;

    private static (double Dx, double Dy) PointAt(double angle, double radius) =>
        (radius * Math.Cos(angle), radius * Math.Sin(angle));

    [Theory]
    [InlineData(0, 0)]        // 12 点方向
    [InlineData(90, 0.25)]    // 3 点方向
    [InlineData(180, 0.5)]    // 6 点方向
    [InlineData(270, 0.75)]   // 9 点方向
    public void Angle_is_measured_clockwise_from_twelve_oclock(int screenDegrees, double expectedTurns)
    {
        var screen = (((screenDegrees - 90) % 360) * Math.PI / 180);
        var (dx, dy) = PointAt(screen, 10);

        Assert.Equal(expectedTurns * Math.PI * 2, RadialLayout.AngleAt(dx, dy), 6);
    }

    [Fact]
    public void Clicking_a_slice_selects_that_slice_not_its_neighbour()
    {
        // 四块各占 90° 的扇区，按顺时针方向排列。
        var slices = new List<RadialSlice>
        {
            new(1, 0, Math.PI / 2),
            new(1, Math.PI / 2, Math.PI / 2),
            new(1, Math.PI, Math.PI / 2),
            new(1, 3 * Math.PI / 2, Math.PI / 2),
        };

        // 12 点、3 点、6 点、9 点方向各点一下，落点必须和扇区的顺序一致。
        Assert.Equal(0, HitAt(slices, screenAngle: -Math.PI / 2));
        Assert.Equal(1, HitAt(slices, screenAngle: 0));
        Assert.Equal(2, HitAt(slices, screenAngle: Math.PI / 2));
        Assert.Equal(3, HitAt(slices, screenAngle: Math.PI));
    }

    [Fact]
    public void Slice_crossing_twelve_oclock_still_hits()
    {
        var slices = new List<RadialSlice> { new(1, 5.5, 1.0) };

        Assert.Equal(0, HitAt(slices, screenAngle: -Math.PI / 2 + 0.2));
        Assert.Equal(-1, HitAt(slices, screenAngle: Math.PI));
    }

    [Fact]
    public void Only_the_matching_ring_can_be_hit()
    {
        const double inner = 20;
        const double thickness = 30;
        var slices = new List<RadialSlice> { new(2, 0, Math.PI * 2) };

        // 第一圈里没有扇区，所以点不中；第二圈才命中。
        Assert.Equal(-1, RadialLayout.HitTest(0, -(inner + 10), inner, thickness, Rings, slices));
        Assert.Equal(0, RadialLayout.HitTest(0, -(inner + thickness + 10), inner, thickness, Rings, slices));
    }

    [Fact]
    public void Center_and_outside_are_not_part_of_any_ring()
    {
        const double inner = 20;
        const double thickness = 30;

        Assert.Equal(0, RadialLayout.RingAt(0, 0, inner, thickness, Rings));
        Assert.Equal(0, RadialLayout.RingAt(0, -(inner + thickness * Rings + 5), inner, thickness, Rings));
    }

    [Fact]
    public void A_single_full_circle_is_hit_everywhere()
    {
        var slices = new List<RadialSlice> { new(1, 0, Math.PI * 2) };

        Assert.True(RadialLayout.Contains(0, 0, Math.PI * 2));
        Assert.True(RadialLayout.Contains(2.5, 0, Math.PI * 2));
        Assert.Equal(0, HitAt(slices, screenAngle: 2.5));
    }

    private static int HitAt(List<RadialSlice> slices, double screenAngle)
    {
        const double inner = 20;
        const double thickness = 30;
        var (dx, dy) = PointAt(screenAngle, inner + (thickness / 2));
        return RadialLayout.HitTest(dx, dy, inner, thickness, Rings, slices);
    }
}

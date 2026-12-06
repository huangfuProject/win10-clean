using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Win10Clean.App.Modules.SpaceLens;
using Win10Clean.Core.Geometry;

namespace Win10Clean.App.Controls;

/// <summary>
/// 空间透镜的同心圆图。中心是选中的目录，外面三圈是它的子目录层级；
/// 每个扇区的角度大小对应占用空间。悬停高亮，点击可以钻进去看下一层。
/// </summary>
public sealed class SunburstControl : FrameworkElement
{
    private const int Rings = 3;
    private const double TwoPi = Math.PI * 2;
    private const double StartAngle = -Math.PI / 2;

    private static readonly Color[] Palette =
    [
        Color.FromRgb(0x2E, 0x7D, 0xD1), Color.FromRgb(0xE8, 0x71, 0x0A), Color.FromRgb(0x00, 0xA3, 0x89),
        Color.FromRgb(0xC7, 0x39, 0x9F), Color.FromRgb(0x7B, 0x61, 0xC9), Color.FromRgb(0xD6, 0x45, 0x50),
        Color.FromRgb(0x1E, 0x9B, 0xD7), Color.FromRgb(0x8C, 0x9B, 0x18), Color.FromRgb(0x0E, 0x8C, 0x7F),
        Color.FromRgb(0xE0, 0xA8, 0x00), Color.FromRgb(0x5B, 0x6B, 0x7F), Color.FromRgb(0xB5, 0x58, 0x1F),
    ];

    private static readonly Brush CenterBrush = new SolidColorBrush(Color.FromRgb(0xFF, 0xFF, 0xFF));
    private static readonly Brush OutlineBrush = new SolidColorBrush(Color.FromArgb(0x40, 0x17, 0x20, 0x2A));
    private static readonly Pen SeparatorPen = new(Brushes.White, 1);
    private static readonly Typeface LabelTypeface = new(new FontFamily("Segoe UI, Microsoft YaHei UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

    /// <summary>画出来的一块扇区。命中测试用同一份记录，保证看到什么就选中什么。</summary>
    private readonly record struct Segment(int Ring, SpaceNode Node, Point LabelCenter, double LabelWidth);

    private readonly List<Segment> _segments = [];
    private readonly List<RadialSlice> _slices = [];
    private Point _center;
    private double _innerRadius;
    private double _thickness;
    private SpaceNode? _hovered;

    public static readonly DependencyProperty RootProperty = DependencyProperty.Register(
        nameof(Root), typeof(SpaceNode), typeof(SunburstControl), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty SelectedProperty = DependencyProperty.Register(
        nameof(Selected), typeof(SpaceNode), typeof(SunburstControl),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty HoveredProperty = DependencyProperty.Register(
        nameof(Hovered), typeof(SpaceNode), typeof(SunburstControl),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault | FrameworkPropertyMetadataOptions.AffectsRender));

    public SpaceNode? Root
    {
        get => (SpaceNode?)GetValue(RootProperty);
        set => SetValue(RootProperty, value);
    }

    public SpaceNode? Selected
    {
        get => (SpaceNode?)GetValue(SelectedProperty);
        set => SetValue(SelectedProperty, value);
    }

    public SpaceNode? Hovered
    {
        get => (SpaceNode?)GetValue(HoveredProperty);
        set => SetValue(HoveredProperty, value);
    }

    public SunburstControl()
    {
        Focusable = false;
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        _segments.Clear();
        _slices.Clear();

        var root = Root;
        if (root is null || ActualWidth < 40 || ActualHeight < 40)
        {
            return;
        }

        var selected = Selected ?? root;
        var size = Math.Min(ActualWidth, ActualHeight);
        var outer = size / 2 - 3;
        var thickness = outer / (Rings + 0.7);
        var inner = thickness * 0.7;
        var center = new Point(ActualWidth / 2, ActualHeight / 2);

        _thickness = thickness;
        _innerRadius = inner;
        _center = center;

        var pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        // 先画每一圈的外轮廓，让扇区之间有细白线分隔。
        for (var ring = 1; ring <= Rings; ring++)
        {
            var radius = inner + ring * thickness;
            dc.DrawEllipse(null, SeparatorPen, center, radius, radius);
        }

        DrawLevel(dc, selected.Children, StartAngle, TwoPi, ring: 1, inner: inner, hueIndex: null, pixelsPerDip);
        dc.DrawEllipse(CenterBrush, null, center, inner, inner);

        var centerSize = inner * 1.7;
        var name = CreateText(TrimName(selected.Name), 13, Brushes.Black, pixelsPerDip, centerSize);
        var sizeText = CreateText(selected.SizeText, 12, OutlineBrush, pixelsPerDip, centerSize);
        var share = root.Bytes > 0 ? (double)selected.Bytes / root.Bytes : 0;
        var shareText = CreateText(share >= 0.999 ? "全部空间" : $"占 {share:P0}", 11, OutlineBrush, pixelsPerDip, centerSize);
        var totalHeight = name.Height + sizeText.Height + shareText.Height + 2;
        dc.DrawText(name, new Point(center.X - name.Width / 2, center.Y - totalHeight / 2));
        dc.DrawText(sizeText, new Point(center.X - sizeText.Width / 2, center.Y - totalHeight / 2 + name.Height + 1));
        dc.DrawText(shareText, new Point(center.X - shareText.Width / 2, center.Y - totalHeight / 2 + name.Height + sizeText.Height + 2));
    }

    private void DrawLevel(
        DrawingContext dc,
        IReadOnlyList<SpaceNode> nodes,
        double startAngle,
        double availableSweep,
        int ring,
        double inner,
        int? hueIndex,
        double pixelsPerDip)
    {
        long total = 0;
        foreach (var node in nodes)
        {
            total += node.Bytes;
        }

        if (total <= 0)
        {
            return;
        }

        var center = new Point(ActualWidth / 2, ActualHeight / 2);
        var outer = inner + _thickness;
        var angle = startAngle;

        for (var index = 0; index < nodes.Count; index++)
        {
            var node = nodes[index];
            if (node.Bytes <= 0)
            {
                continue;
            }

            var sweep = (double)node.Bytes / total * availableSweep;
            var hue = hueIndex ?? index % Palette.Length;
            var color = Palette[hue % Palette.Length];

            // 越外圈的层级颜色越浅，同时保持和它所属的一级目录同一个色相。
            var lighten = (ring - 1) * 0.17;
            var levelColor = Color.FromRgb(
                (byte)(color.R + (255 - color.R) * lighten),
                (byte)(color.G + (255 - color.G) * lighten),
                (byte)(color.B + (255 - color.B) * lighten));

            var isHovered = ReferenceEquals(node, _hovered);
            var brush = new SolidColorBrush(isHovered ? Color.FromRgb(0x17, 0x20, 0x2A) : levelColor);
            var geometry = Sector(center, inner, outer, angle, sweep);
            dc.DrawGeometry(brush, SeparatorPen, geometry);

            var mid = angle + sweep / 2;
            var labelCenter = PointOn(center, inner + _thickness / 2, mid);
            var arcLength = sweep * (inner + _thickness / 2);
            // 命中测试按“从 12 点方向顺时针”计量，所以这里存的是折算过的起始角。
            _slices.Add(new RadialSlice(ring, RadialLayout.Normalize(angle - StartAngle), sweep));
            _segments.Add(new Segment(ring, node, labelCenter, Math.Min(outer - inner - 6, arcLength - 6)));

            if (arcLength >= 34 && _thickness >= 15)
            {
                var label = CreateText(TrimName(node.Name), 11, Brushes.White, pixelsPerDip, Math.Max(10, Math.Min(_thickness - 4, arcLength - 8)));
                dc.PushClip(geometry);
                dc.DrawText(label, new Point(labelCenter.X - label.Width / 2, labelCenter.Y - label.Height / 2));
                dc.Pop();
            }

            if (ring < Rings && node.Children.Count > 0)
            {
                DrawLevel(dc, node.Children, angle, sweep, ring + 1, outer, hue, pixelsPerDip);
            }

            angle += sweep;
        }
    }

    private static FormattedText CreateText(string text, double size, Brush brush, double pixelsPerDip, double maxWidth) => new(
        text,
        CultureInfo.CurrentUICulture,
        FlowDirection.LeftToRight,
        LabelTypeface,
        size,
        brush,
        pixelsPerDip)
    {
        MaxTextWidth = Math.Max(12, maxWidth),
        MaxLineCount = 1,
        Trimming = TextTrimming.CharacterEllipsis,
        TextAlignment = TextAlignment.Center,
    };

    private static string TrimName(string name) => name.Length <= 24 ? name : name[..21] + "…";

    // 环形扇区。整圈的情况要拆成两段弧来画，否则起终点重合画不出来。
    private static Geometry Sector(Point center, double inner, double outer, double start, double sweep)
    {
        var geometry = new StreamGeometry();
        var context = geometry.Open();
        var largeArc = sweep > Math.PI;
        var outerStart = PointOn(center, outer, start);
        var outerEnd = PointOn(center, outer, start + sweep);
        var innerEnd = PointOn(center, inner, start + sweep);
        var innerStart = PointOn(center, inner, start);

        context.BeginFigure(outerStart, isFilled: true, isClosed: true);
        if (sweep >= TwoPi - 0.0001)
        {
            context.ArcTo(PointOn(center, outer, start + Math.PI), new Size(outer, outer), 0, false, SweepDirection.Clockwise, true, true);
            context.ArcTo(outerStart, new Size(outer, outer), 0, false, SweepDirection.Clockwise, true, true);
            context.LineTo(innerStart, true, true);
            context.ArcTo(PointOn(center, inner, start + Math.PI), new Size(inner, inner), 0, false, SweepDirection.Counterclockwise, true, true);
            context.ArcTo(innerStart, new Size(inner, inner), 0, false, SweepDirection.Counterclockwise, true, true);
        }
        else
        {
            context.ArcTo(outerEnd, new Size(outer, outer), 0, largeArc, SweepDirection.Clockwise, true, true);
            context.LineTo(innerEnd, true, false);
            context.ArcTo(innerStart, new Size(inner, inner), 0, largeArc, SweepDirection.Counterclockwise, true, false);
        }

        context.Close();
        geometry.Freeze();
        return geometry;
    }

    private static Point PointOn(Point center, double radius, double angle) =>
        new(center.X + radius * Math.Cos(angle), center.Y + radius * Math.Sin(angle));

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var hit = HitTest(e.GetPosition(this));
        if (!ReferenceEquals(_hovered, hit))
        {
            _hovered = hit;
            SetCurrentValue(HoveredProperty, hit);
            InvalidateVisual();
        }
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hovered is not null)
        {
            _hovered = null;
            SetCurrentValue(HoveredProperty, null);
            InvalidateVisual();
        }
    }

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        var hit = HitTest(e.GetPosition(this));
        if (hit is { CanDrillDown: true, IsAggregate: false })
        {
            SetCurrentValue(SelectedProperty, hit);
            e.Handled = true;
        }
    }

    private SpaceNode? HitTest(Point point)
    {
        if (_segments.Count == 0)
        {
            return null;
        }

        var index = RadialLayout.HitTest(
            point.X - _center.X,
            point.Y - _center.Y,
            _innerRadius,
            _thickness,
            Rings,
            _slices);

        return index < 0 ? null : _segments[index].Node;
    }

    protected override void OnMouseEnter(MouseEventArgs e)
    {
        base.OnMouseEnter(e);
        Cursor = Cursors.Hand;
    }
}

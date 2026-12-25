using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace ZCode.Controls;

/// <summary>
/// Lightweight vector occupancy ring (ZCodeBox context indicator). The view supplies the colour
/// band (Sky / Warning / Danger) as a brush; the control only draws the arc, so it stays
/// dependency-free and NativeAOT-safe.
/// </summary>
public sealed class ContextRing : Control
{
    public static readonly StyledProperty<double> RatioProperty =
        AvaloniaProperty.Register<ContextRing, double>(nameof(Ratio));

    public static readonly StyledProperty<IBrush?> StrokeProperty =
        AvaloniaProperty.Register<ContextRing, IBrush?>(nameof(Stroke));

    public static readonly StyledProperty<IBrush?> TrackProperty =
        AvaloniaProperty.Register<ContextRing, IBrush?>(nameof(Track));

    public static readonly StyledProperty<double> StrokeThicknessProperty =
        AvaloniaProperty.Register<ContextRing, double>(nameof(StrokeThickness), 3.0);

    static ContextRing()
    {
        AffectsRender<ContextRing>(RatioProperty, StrokeProperty, TrackProperty,
            StrokeThicknessProperty);
    }

    public double Ratio
    {
        get => GetValue(RatioProperty);
        set => SetValue(RatioProperty, value);
    }

    public IBrush? Stroke
    {
        get => GetValue(StrokeProperty);
        set => SetValue(StrokeProperty, value);
    }

    public IBrush? Track
    {
        get => GetValue(TrackProperty);
        set => SetValue(TrackProperty, value);
    }

    public double StrokeThickness
    {
        get => GetValue(StrokeThicknessProperty);
        set => SetValue(StrokeThicknessProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        var size = Math.Min(Bounds.Width, Bounds.Height);
        if (size <= 0 || Stroke is not { } stroke) return;

        var thickness = Math.Max(1, Math.Min(StrokeThickness, size / 2 - 1));
        var radius = (size - thickness) / 2;
        var center = new Point(Bounds.Width / 2, Bounds.Height / 2);
        var ratio = Math.Clamp(Ratio, 0, 1);

        if (Track is { } track)
        {
            context.DrawEllipse(null, new Pen(track, thickness), center, radius, radius);
        }

        if (ratio <= 0.0001) return;

        if (ratio >= 0.9999)
        {
            context.DrawEllipse(null, new Pen(stroke, thickness, lineCap: PenLineCap.Round),
                center, radius, radius);
            return;
        }

        var sweep = ratio * 360.0;
        var start = PointOnCircle(center, radius, -90);
        var end = PointOnCircle(center, radius, -90 + sweep);
        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(start, isFilled: false);
            ctx.ArcTo(end, new Size(radius, radius), 0, sweep > 180, SweepDirection.Clockwise);
            ctx.EndFigure(false);
        }

        context.DrawGeometry(null, new Pen(stroke, thickness, lineCap: PenLineCap.Round), geometry);
    }

    private static Point PointOnCircle(Point center, double radius, double degrees)
    {
        var radians = degrees * Math.PI / 180.0;
        return new Point(center.X + radius * Math.Cos(radians),
            center.Y + radius * Math.Sin(radians));
    }
}

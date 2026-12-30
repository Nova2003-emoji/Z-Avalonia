using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace ZCode.Controls;

/// <summary>
/// Crisp monochrome 24×24 Lucide-style stroke vector icon rendered directly via
/// <see cref="DrawingContext"/>. Zero reflection (100% NativeAOT safe), exact optical framing
/// without stretching non-square strokes, and live <see cref="Foreground"/> theming.
/// </summary>
public sealed class LucideIcon : Control
{
    public static readonly StyledProperty<Geometry?> DataProperty =
        AvaloniaProperty.Register<LucideIcon, Geometry?>(nameof(Data));

    public static readonly StyledProperty<string?> IconKeyProperty =
        AvaloniaProperty.Register<LucideIcon, string?>(nameof(IconKey));

    public static readonly StyledProperty<IBrush?> ForegroundProperty =
        AvaloniaProperty.Register<LucideIcon, IBrush?>(nameof(Foreground));

    public static readonly StyledProperty<double> StrokeThicknessProperty =
        AvaloniaProperty.Register<LucideIcon, double>(nameof(StrokeThickness), 1.75);

    public static readonly StyledProperty<bool> IsFilledProperty =
        AvaloniaProperty.Register<LucideIcon, bool>(nameof(IsFilled), false);

    static LucideIcon()
    {
        AffectsRender<LucideIcon>(DataProperty, IconKeyProperty, ForegroundProperty, StrokeThicknessProperty, IsFilledProperty);
        AffectsMeasure<LucideIcon>(DataProperty, IconKeyProperty);
    }

    public LucideIcon()
    {
        Width = 14;
        Height = 14;
        IsHitTestVisible = false;
    }

    public Geometry? Data
    {
        get => GetValue(DataProperty);
        set => SetValue(DataProperty, value);
    }

    public string? IconKey
    {
        get => GetValue(IconKeyProperty);
        set => SetValue(IconKeyProperty, value);
    }

    public IBrush? Foreground
    {
        get => GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    public double StrokeThickness
    {
        get => GetValue(StrokeThicknessProperty);
        set => SetValue(StrokeThicknessProperty, value);
    }

    public bool IsFilled
    {
        get => GetValue(IsFilledProperty);
        set => SetValue(IsFilledProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var w = double.IsNaN(Width) ? 14 : Width;
        var h = double.IsNaN(Height) ? 14 : Height;
        return new Size(w, h);
    }

    public override void Render(DrawingContext context)
    {
        var data = Data;
        if (data is null && IconKey is { Length: > 0 } key)
        {
            if (this.TryFindResource(key, ActualThemeVariant, out var res) && res is Geometry g)
            {
                data = g;
            }
            else if (Application.Current is not null &&
                     Application.Current.TryFindResource(key, ActualThemeVariant, out var appRes) &&
                     appRes is Geometry appGeom)
            {
                data = appGeom;
            }
        }
        if (data is null) return;

        var brush = Foreground ?? Avalonia.Controls.Documents.TextElement.GetForeground(this) ?? Brushes.Gray;
        var bounds = Bounds;
        if (bounds.Width <= 0 || bounds.Height <= 0) return;

        var scale = Math.Min(bounds.Width, bounds.Height) / 24.0;
        var offsetX = (bounds.Width - 24.0 * scale) * 0.5;
        var offsetY = (bounds.Height - 24.0 * scale) * 0.5;

        var matrix = Matrix.CreateScale(scale, scale) * Matrix.CreateTranslation(offsetX, offsetY);
        using (context.PushTransform(matrix))
        {
            if (IsFilled)
            {
                context.DrawGeometry(brush, null, data);
            }
            else
            {
                var pen = new Pen(brush, StrokeThickness, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
                context.DrawGeometry(null, pen, data);
            }
        }
    }
}

using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace WayPoint.App;

public sealed class RibbonGlyph : Control
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
        nameof(Text), typeof(string), typeof(RibbonGlyph),
        new FrameworkPropertyMetadata(string.Empty,
            FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    static RibbonGlyph()
    {
        FocusableProperty.OverrideMetadata(typeof(RibbonGlyph), new FrameworkPropertyMetadata(false));
        ForegroundProperty.OverrideMetadata(typeof(RibbonGlyph),
            new FrameworkPropertyMetadata(Brushes.Black, FrameworkPropertyMetadataOptions.AffectsRender));
    }

    public string Text
    {
        get => (string)GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    protected override Size MeasureOverride(Size constraint)
    {
        var bounds = FormatText().BuildGeometry(new Point()).Bounds;
        return bounds.IsEmpty ? new Size() : new Size(bounds.Width, bounds.Height);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        var text = FormatText();
        var bounds = text.BuildGeometry(new Point()).Bounds;
        if (bounds.IsEmpty) return;

        // Font line boxes include space above and below the visible glyphs.
        var origin = new Point(
            (RenderSize.Width - bounds.Width) / 2 - bounds.Left,
            (RenderSize.Height - bounds.Height) / 2 - bounds.Top);
        drawingContext.DrawText(text, origin);
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        InvalidateMeasure();
        InvalidateVisual();
    }

    private FormattedText FormatText() => new(
        Text ?? string.Empty, CultureInfo.CurrentUICulture, FlowDirection,
        new Typeface(FontFamily, FontStyle, FontWeight, FontStretch), FontSize,
        Foreground, VisualTreeHelper.GetDpi(this).PixelsPerDip);
}

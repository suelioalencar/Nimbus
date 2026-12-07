using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Nimbus.Widgets;

/// <summary>
/// What one widget shows. The host builds it for a fixed size (Small or Medium), puts <see cref="Root"/> in a
/// <see cref="WidgetWindow"/> and calls <see cref="Update"/> when the content says it is due. Colours come from the theme
/// brushes (DynamicResource), so light and dark need no extra code.
/// </summary>
internal abstract class WidgetContent
{
    /// <summary>Space between the frosted edge and the content (DIP).</summary>
    protected const double Pad = 16;

    protected WidgetContent(string size) { Size = WidgetLayout.NormalizeSize(size); }

    public string Size { get; }
    protected bool IsMedium => Size == "Medium";

    public abstract string Kind { get; }

    /// <summary>The content, built once in the constructor.</summary>
    public FrameworkElement Root { get; protected set; }

    /// <summary>How often the values change. Null = once a minute, on the minute.</summary>
    public virtual TimeSpan? Interval => null;

    /// <summary>True when something on screen changes every second (the host then ticks every second).</summary>
    public virtual bool NeedsSeconds => false;

    /// <summary>What a screen reader says for this widget, with the current values.</summary>
    public string AccessibleName { get; protected set; } = "";

    /// <summary>Reads the current values and shows them.</summary>
    public abstract void Update(DateTime now);

    /// <summary>The widget was clicked (pressed and released without being dragged).</summary>
    public virtual void OnClick() { }

    /// <summary>The widget's window closed: drop work that is still running.</summary>
    public virtual void Dispose() { }

    // ---------- building blocks ----------
    /// <summary>A one-line label in a theme brush. <paramref name="display"/> uses the display face for big numbers.</summary>
    protected static TextBlock Label(double size, FontWeight weight, string brush = "Brush.Text", bool display = false)
    {
        var t = new TextBlock
        {
            FontSize = size, FontWeight = weight, TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap, Focusable = false,
        };
        t.SetResourceReference(TextBlock.ForegroundProperty, brush);
        if (display) t.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Display");
        return t;
    }

    /// <summary>Shrinks its content to fit (never grows it): long times or translations stay inside the widget.</summary>
    protected static Viewbox Fit(UIElement child, HorizontalAlignment align = HorizontalAlignment.Left) => new()
    {
        Child = child, Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly,
        HorizontalAlignment = align, VerticalAlignment = VerticalAlignment.Bottom,
    };

    /// <summary>
    /// A thin level bar. The two star columns share the width in proportion to the value, so it needs no measuring.
    /// The value is always also shown as a number; the bar is only a quick visual.
    /// </summary>
    protected sealed class LevelBar
    {
        private readonly ColumnDefinition _filled = new(), _rest = new();
        public Border Element { get; }

        public LevelBar(double height = 6)
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(_filled);
            grid.ColumnDefinitions.Add(_rest);
            var fill = new Border { CornerRadius = new CornerRadius(height / 2) };
            fill.SetResourceReference(Border.BackgroundProperty, "Brush.Text");
            grid.Children.Add(fill);
            Element = new Border { Height = height, CornerRadius = new CornerRadius(height / 2), Child = grid, ClipToBounds = true };
            Element.SetResourceReference(Border.BackgroundProperty, "Brush.Track");
            Set(0);
        }

        /// <summary>0..1.</summary>
        public void Set(double fraction)
        {
            double f = double.IsNaN(fraction) ? 0 : Math.Clamp(fraction, 0, 1);
            _filled.Width = new GridLength(f, GridUnitType.Star);
            _rest.Width = new GridLength(1 - f, GridUnitType.Star);
        }
    }
}

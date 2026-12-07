using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using Nimbus.Core;

namespace Nimbus.Widgets;

/// <summary>
/// An analog clock: large numerals 1-12, a ring of small minute numerals, thick hour and minute hands and a pivot with an accent centre. It moves once
/// a minute (no second hand, so the widget stays as cheap as the others). Medium puts the weekday and the date beside the face.
/// </summary>
internal sealed class ClockWidget : WidgetContent
{
    private readonly RotateTransform _hour = new(0, 50, 50), _minute = new(0, 50, 50);
    private readonly TextBlock _weekday, _date;
    private string _shown;

    public override string Kind => "Clock";

    public ClockWidget(string size) : base(size)
    {
        var face = new Canvas { Width = 100, Height = 100 };

        // Like the watch face: big numerals 1-12 on an inner ring, small minute numerals (0, 5 ... 55) on an outer ring.
        for (int i = 1; i <= 12; i++)
        {
            double a = i * Math.PI / 6, sin = Math.Sin(a), cos = Math.Cos(a);
            face.Children.Add(Numeral(i.ToString(CultureInfo.InvariantCulture), 50 + sin * 24, 50 - cos * 24, 11.5, FontWeights.SemiBold, 1));
            face.Children.Add(Numeral((i % 12 * 5).ToString(CultureInfo.InvariantCulture), 50 + sin * 34.5, 50 - cos * 34.5, 4.6, FontWeights.Normal, 0.9));
        }

        face.Children.Add(Hand(_hour, 22, 4.6));
        face.Children.Add(Hand(_minute, 31, 3.2));

        var pivot = new Ellipse { Width = 8.4, Height = 8.4 };
        pivot.SetResourceReference(Shape.FillProperty, "Brush.Text");
        Canvas.SetLeft(pivot, 45.8);
        Canvas.SetTop(pivot, 45.8);
        face.Children.Add(pivot);
        var hole = new Ellipse { Width = 3, Height = 3 };
        hole.SetResourceReference(Shape.FillProperty, "Brush.Accent");
        Canvas.SetLeft(hole, 48.5);
        Canvas.SetTop(hole, 48.5);
        face.Children.Add(hole);

        // No background of its own: the frosted glass of the widget shows through, and the theme colours keep it readable.
        var dial = new Viewbox { Child = face, Stretch = Stretch.Uniform };
        var root = new Grid();

        if (IsMedium)
        {
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            dial.Width = dial.Height = 170;
            _weekday = Label(24, FontWeights.SemiBold, display: true);
            _date = Label(15, FontWeights.Normal, "Brush.SecondaryText");
            var text = new StackPanel { Margin = new Thickness(8, 0, Pad, 0), VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(_weekday);
            text.Children.Add(_date);
            Grid.SetColumn(text, 1);
            root.Children.Add(dial);
            root.Children.Add(text);
        }
        else root.Children.Add(dial);
        Root = root;
    }

    private static Line Hand(RotateTransform rotation, double length, double thickness)
    {
        var hand = new Line
        {
            X1 = 50, Y1 = 50, X2 = 50, Y2 = 50 - length, StrokeThickness = thickness,
            StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, RenderTransform = rotation,
        };
        hand.SetResourceReference(Shape.StrokeProperty, "Brush.Text");
        return hand;
    }

    /// <summary>A number centred on a point of the 100 x 100 face.</summary>
    private static TextBlock Numeral(string text, double cx, double cy, double size, FontWeight weight, double opacity)
    {
        double w = size * 2.4, h = size * 1.5;
        var t = new TextBlock
        {
            Text = text, Width = w, Height = h, FontSize = size, FontWeight = weight, Opacity = opacity,
            TextAlignment = TextAlignment.Center, LineHeight = h, LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
        };
        t.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text");
        t.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Display");
        Canvas.SetLeft(t, cx - w / 2);
        Canvas.SetTop(t, cy - h / 2);
        return t;
    }

    public override void Update(DateTime now)
    {
        var c = CultureInfo.CurrentCulture;
        string weekday = now.ToString("dddd", c);
        string date = now.ToString(c.DateTimeFormat.MonthDayPattern, c);

        string key = now.ToString("HH:mm", CultureInfo.InvariantCulture) + "|" + weekday + "|" + date;
        if (key == _shown) return;
        _shown = key;

        _minute.Angle = now.Minute * 6;
        _hour.Angle = (now.Hour % 12) * 30 + now.Minute * 0.5;
        if (_weekday != null) { _weekday.Text = weekday; _date.Text = date; }

        bool h24 = SettingsStore.Current.Clock24Hour;
        string time = now.ToString(h24 ? "HH:mm" : "h:mm tt", c);
        AccessibleName = Loc.F("Clock widget, {0}, {1}", time, weekday + ", " + date);
    }
}

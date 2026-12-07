using System.Windows;
using System.Windows.Media;

namespace Nimbus.ActivityMonitor;

/// <summary>A small live line graph: one or more series that scroll to the left as new values arrive.</summary>
internal sealed class GraphView : FrameworkElement
{
    private const int Points = 90;
    private readonly List<(Color Color, List<double> Values)> _series = new();
    private double _fixedMax;

    /// <summary>Sets the series (their colours) and the highest value the graph shows; 0 lets it follow the data.</summary>
    public void Setup(double fixedMax, params Color[] colors)
    {
        _fixedMax = fixedMax;
        _series.Clear();
        foreach (var c in colors) _series.Add((c, new List<double>()));
        InvalidateVisual();
    }

    public void Add(params double[] values)
    {
        for (int i = 0; i < _series.Count && i < values.Length; i++)
        {
            var list = _series[i].Values;
            list.Add(values[i]);
            if (list.Count > Points) list.RemoveAt(0);
        }
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w < 4 || h < 4) return;
        var grid = new Pen(new SolidColorBrush(Color.FromArgb(0x26, 255, 255, 255)), 1);
        for (int i = 1; i < 4; i++) dc.DrawLine(grid, new Point(0, h * i / 4), new Point(w, h * i / 4));

        double max = _fixedMax > 0 ? _fixedMax : Math.Max(1, _series.SelectMany(s => s.Values).DefaultIfEmpty(1).Max() * 1.15);
        foreach (var (color, values) in _series)
        {
            if (values.Count < 2) continue;
            var geo = new StreamGeometry();
            using (var ctx = geo.Open())
            {
                for (int i = 0; i < values.Count; i++)
                {
                    double x = w - (values.Count - 1 - i) * w / (Points - 1);
                    double y = h - Math.Min(1, values[i] / max) * (h - 2) - 1;
                    if (i == 0) ctx.BeginFigure(new Point(x, y), false, false); else ctx.LineTo(new Point(x, y), true, true);
                }
            }
            geo.Freeze();
            dc.DrawGeometry(null, new Pen(new SolidColorBrush(color), 1.3) { LineJoin = PenLineJoin.Round }, geo);
        }
    }
}

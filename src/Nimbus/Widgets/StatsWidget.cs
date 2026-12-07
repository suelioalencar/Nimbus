using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Nimbus.ActivityMonitor;
using Nimbus.Core;

namespace Nimbus.Widgets;

/// <summary>
/// Processor load and memory in use, as numbers with level bars, read every 2 seconds the same way Activity Monitor
/// reads them (whole-machine CPU times and the performance counters). Medium adds the process count and the memory in GB.
/// Reading order: CPU, then memory.
/// </summary>
internal sealed class StatsWidget : WidgetContent
{
    private readonly TextBlock _cpu, _mem, _cpuDetail, _memDetail;
    private readonly LevelBar _cpuBar = new(5), _memBar = new(5);
    private (long Idle, long Kernel, long User) _last;

    public override string Kind => "Stats";
    public override TimeSpan? Interval => TimeSpan.FromSeconds(2);

    public StatsWidget(string size) : base(size)
    {
        _last = SystemProcesses.CpuTimes(); // the first reading needs a baseline to compare against

        var root = new Grid { Margin = new Thickness(Pad) };
        _cpu = Value();
        _mem = Value();
        _cpuDetail = Detail();
        _memDetail = Detail();

        if (IsMedium)
        {
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var cpu = Column("CPU", _cpu, _cpuBar, _cpuDetail);
            var mem = Column("Memory", _mem, _memBar, _memDetail);
            Grid.SetColumn(mem, 2);
            root.Children.Add(cpu);
            root.Children.Add(mem);
        }
        else
        {
            var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            stack.Children.Add(Row("CPU", _cpu));
            stack.Children.Add(_cpuBar.Element);
            var memRow = Row("Memory", _mem);
            memRow.Margin = new Thickness(0, 16, 0, 0);
            stack.Children.Add(memRow);
            stack.Children.Add(_memBar.Element);
            _memDetail.Margin = new Thickness(0, 6, 0, 0);
            stack.Children.Add(_memDetail);
            root.Children.Add(stack);
        }
        Root = root;
    }

    private TextBlock Value()
    {
        var t = Label(IsMedium ? 40 : 22, FontWeights.SemiBold, display: true);
        t.TextTrimming = TextTrimming.None;
        t.Text = "--";
        return t;
    }

    private static TextBlock Detail() => Label(11, FontWeights.Normal, "Brush.SecondaryText");

    /// <summary>Small: the name on the left, the number on the right, the bar underneath.</summary>
    private static Grid Row(string name, TextBlock value)
    {
        var g = new Grid { Margin = new Thickness(0, 0, 0, 4) };
        var label = Label(12, FontWeights.SemiBold, "Brush.SecondaryText");
        label.Text = Loc.T(name);
        label.VerticalAlignment = VerticalAlignment.Center;
        value.HorizontalAlignment = HorizontalAlignment.Right;
        g.Children.Add(label);
        g.Children.Add(value);
        return g;
    }

    /// <summary>Medium: the name, a large number, the bar and a detail line.</summary>
    private static StackPanel Column(string name, TextBlock value, LevelBar bar, TextBlock detail)
    {
        var s = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var label = Label(13, FontWeights.SemiBold, "Brush.SecondaryText");
        label.Text = Loc.T(name);
        s.Children.Add(label);
        s.Children.Add(Fit(value));
        bar.Element.Margin = new Thickness(0, 4, 0, 6);
        s.Children.Add(bar.Element);
        s.Children.Add(detail);
        return s;
    }

    public override void Update(DateTime now)
    {
        var c = CultureInfo.CurrentCulture;

        // CPU: the share of the time since the last reading that was not idle (kernel time includes idle time).
        var t = SystemProcesses.CpuTimes();
        long idle = t.Idle - _last.Idle, total = (t.Kernel - _last.Kernel) + (t.User - _last.User);
        _last = t;
        int? cpu = total > 0 ? (int)Math.Round(Math.Clamp(1.0 - (double)idle / total, 0, 1) * 100) : null;

        var m = SystemProcesses.Memory();
        int mem = m.PhysicalTotal > 0 ? (int)Math.Round(100.0 * (m.PhysicalTotal - m.PhysicalAvailable) / m.PhysicalTotal) : 0;
        double usedGb = (m.PhysicalTotal - m.PhysicalAvailable) / 1073741824.0, totalGb = m.PhysicalTotal / 1073741824.0;

        if (cpu is int cp)
        {
            _cpu.Text = cp.ToString(c) + "%";
            _cpuBar.Set(cp / 100.0);
        }
        _mem.Text = mem.ToString(c) + "%";
        _memBar.Set(mem / 100.0);
        _memDetail.Text = Loc.F("{0:0.0} of {1:0.0} GB", usedGb, totalGb);
        if (IsMedium) _cpuDetail.Text = Loc.F("{0} processes", m.Processes);

        AccessibleName = cpu is int p
            ? Loc.F("System stats widget, CPU {0} percent, memory {1} percent", p, mem)
            : Loc.F("System stats widget, memory {0} percent", mem);
    }
}

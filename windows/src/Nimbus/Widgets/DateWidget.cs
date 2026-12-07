using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Nimbus.Core;

namespace Nimbus.Widgets;

/// <summary>The month, a very large day number and the weekday. Medium adds the full date and the week number.</summary>
internal sealed class DateWidget : WidgetContent
{
    private readonly TextBlock _month, _day, _weekday, _more;
    private string _shown;

    public override string Kind => "Date";

    public DateWidget(string size) : base(size)
    {
        _month = Label(13, FontWeights.Bold, "Brush.Accent");
        _month.VerticalAlignment = VerticalAlignment.Top;
        _day = Label(IsMedium ? 84 : 64, FontWeights.SemiBold, display: true);
        _day.TextTrimming = TextTrimming.None;
        _weekday = Label(IsMedium ? 17 : 14, FontWeights.SemiBold, "Brush.SecondaryText");
        _more = Label(13, FontWeights.Normal, "Brush.SecondaryText");

        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom };
        stack.Children.Add(Fit(_day));
        stack.Children.Add(_weekday);
        if (IsMedium) { _more.Margin = new Thickness(0, 2, 0, 0); stack.Children.Add(_more); }

        var root = new Grid { Margin = new Thickness(Pad) };
        root.Children.Add(_month);
        root.Children.Add(stack);
        Root = root;
    }

    public override void Update(DateTime now)
    {
        var c = CultureInfo.CurrentCulture;
        string key = now.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + c.Name;
        if (key == _shown) return;
        _shown = key;

        _month.Text = now.ToString("MMMM", c).ToUpper(c);
        _day.Text = now.Day.ToString(c);
        _weekday.Text = now.ToString("dddd", c);
        int week = c.Calendar.GetWeekOfYear(now, c.DateTimeFormat.CalendarWeekRule, c.DateTimeFormat.FirstDayOfWeek);
        _more.Text = now.ToString("D", c) + " · " + Loc.F("Week {0}", week);
        AccessibleName = Loc.F("Date widget, {0}", now.ToString("D", c));
    }
}

/// <summary>Free space on the system drive as a number with a level bar. Medium adds the sizes in GB.</summary>
internal sealed class StorageWidget : WidgetContent
{
    private readonly TextBlock _title, _free, _detail;
    private readonly LevelBar _bar = new();
    private string _shown;

    public override string Kind => "Storage";

    public StorageWidget(string size) : base(size)
    {
        _title = Label(13, FontWeights.SemiBold, "Brush.SecondaryText");
        _title.Text = Loc.T("Storage");
        _title.VerticalAlignment = VerticalAlignment.Top;
        _free = Label(IsMedium ? 52 : 40, FontWeights.SemiBold, display: true);
        _free.TextTrimming = TextTrimming.None;
        _detail = Label(12, FontWeights.Normal, "Brush.SecondaryText");
        _detail.Margin = new Thickness(0, 2, 0, 8);

        var gauge = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom };
        gauge.Children.Add(Fit(_free));
        gauge.Children.Add(_detail);
        gauge.Children.Add(_bar.Element);

        var root = new Grid { Margin = new Thickness(Pad) };
        root.Children.Add(_title);
        root.Children.Add(gauge);
        Root = root;
    }

    public override void Update(DateTime now)
    {
        long total, free;
        try
        {
            var d = new System.IO.DriveInfo(System.IO.Path.GetPathRoot(Environment.SystemDirectory));
            total = d.TotalSize;
            free = d.AvailableFreeSpace;
        }
        catch { return; }

        string key = (free / 104857600) + "|" + total;
        if (key == _shown) return;
        _shown = key;

        var c = CultureInfo.CurrentCulture;
        double freeGb = free / 1073741824.0, totalGb = total / 1073741824.0;
        _free.Text = Loc.F("{0:0} GB", freeGb);
        _detail.Text = IsMedium ? Loc.F("free of {0:0} GB", totalGb) : Loc.T("free");
        _bar.Set(total > 0 ? 1.0 - (double)free / total : 0);
        AccessibleName = Loc.F("Storage widget, {0:0} GB free of {1:0} GB", freeGb, totalGb);
    }
}

/// <summary>How far through the year it is: the percentage and a bar. Medium adds the day count and the days left.</summary>
internal sealed class YearWidget : WidgetContent
{
    private readonly TextBlock _title, _percent, _detail;
    private readonly LevelBar _bar = new();
    private string _shown;

    public override string Kind => "Year";

    public YearWidget(string size) : base(size)
    {
        _title = Label(13, FontWeights.SemiBold, "Brush.SecondaryText");
        _title.VerticalAlignment = VerticalAlignment.Top;
        _percent = Label(IsMedium ? 52 : 44, FontWeights.SemiBold, display: true);
        _percent.TextTrimming = TextTrimming.None;
        _detail = Label(12, FontWeights.Normal, "Brush.SecondaryText");
        _detail.Margin = new Thickness(0, 2, 0, 8);

        var gauge = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom };
        gauge.Children.Add(Fit(_percent));
        gauge.Children.Add(_detail);
        gauge.Children.Add(_bar.Element);

        var root = new Grid { Margin = new Thickness(Pad) };
        root.Children.Add(_title);
        root.Children.Add(gauge);
        Root = root;
    }

    public override void Update(DateTime now)
    {
        string key = now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        if (key == _shown) return;
        _shown = key;

        var c = CultureInfo.CurrentCulture;
        int days = DateTime.IsLeapYear(now.Year) ? 366 : 365, day = now.DayOfYear;
        int pct = (int)Math.Floor(100.0 * day / days);
        _title.Text = now.Year.ToString(c);
        _percent.Text = pct.ToString(c) + "%";
        _detail.Text = IsMedium ? Loc.F("Day {0} of {1}, {2} days left", day, days, days - day) : Loc.F("{0} days left", days - day);
        _bar.Set(day / (double)days);
        AccessibleName = Loc.F("Year widget, {0} percent of {1} done, {2} days left", pct, now.Year, days - day);
    }
}

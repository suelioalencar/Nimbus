using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Nimbus.Core;

namespace Nimbus.Widgets;

/// <summary>
/// This month with today marked (a filled disc and bold digits, not colour alone). Medium adds the next events from the
/// calendars Nimbus already reads (<see cref="CalendarService"/>). Reading order: month, today, then the next event.
/// Events are fetched at most every 30 minutes; a failure shows its message and waits for the next turn, it never retries
/// in a loop. Small never asks for events at all.
/// </summary>
internal sealed class CalendarWidget : WidgetContent
{
    private static readonly TimeSpan RefreshEvery = TimeSpan.FromMinutes(30);
    private const int UpcomingDays = 7, MaxEvents = 3;

    private readonly TextBlock _month;
    private readonly UniformGrid _days = new() { Columns = 7 };
    private readonly StackPanel _events = new();
    private DateTime _gridFor = DateTime.MinValue;
    private DateTime _lastFetch = DateTime.MinValue;
    private bool _fetching, _disposed;
    private List<CalendarEvent> _all;
    private string _error;
    private string _date = "";

    public override string Kind => "Calendar";

    public CalendarWidget(string size) : base(size)
    {
        _month = Label(13, FontWeights.SemiBold);
        _month.Margin = new Thickness(2, 0, 0, 4);

        var names = new UniformGrid { Columns = 7 };
        var fdow = CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek;
        for (int i = 0; i < 7; i++)
        {
            var d = (DayOfWeek)(((int)fdow + i) % 7);
            var t = Label(10, FontWeights.SemiBold, "Brush.SecondaryText");
            t.Text = CultureInfo.CurrentCulture.DateTimeFormat.GetShortestDayName(d);
            t.TextTrimming = TextTrimming.None;
            t.HorizontalAlignment = HorizontalAlignment.Center;
            names.Children.Add(t);
        }

        var month = new StackPanel { Width = 138, VerticalAlignment = VerticalAlignment.Top };
        month.Children.Add(_month);
        month.Children.Add(names);
        month.Children.Add(_days);

        if (!IsMedium)
        {
            month.Margin = new Thickness(Pad);
            Root = month;
            return;
        }

        var root = new Grid { Margin = new Thickness(Pad) };
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        root.Children.Add(month);
        _events.Margin = new Thickness(18, 2, 0, 0);
        Grid.SetColumn(_events, 1);
        root.Children.Add(_events);
        Root = root;
    }

    public override void Update(DateTime now)
    {
        if (_gridFor != now.Date) BuildMonth(now.Date);
        if (IsMedium)
        {
            if (!_fetching && now - _lastFetch >= RefreshEvery) _ = FetchAsync();
            else ShowEvents(now); // "Today"/"Tomorrow" and past events change as time goes by
        }
        UpdateName(now);
    }

    public override void Dispose() => _disposed = true;

    // ---------- month ----------
    private void BuildMonth(DateTime today)
    {
        _gridFor = today;
        var c = CultureInfo.CurrentCulture;
        _month.Text = today.ToString("MMMM", c);
        _date = today.ToString("D", c);

        var first = new DateTime(today.Year, today.Month, 1);
        int lead = ((int)first.DayOfWeek - (int)c.DateTimeFormat.FirstDayOfWeek + 7) % 7;
        int count = DateTime.DaysInMonth(today.Year, today.Month);
        int rows = (lead + count + 6) / 7;
        double cell = rows > 5 ? 17 : 19;

        _days.Children.Clear();
        _days.Rows = rows;
        for (int i = 0; i < rows * 7; i++)
        {
            int day = i - lead + 1;
            var digit = Label(10.5, FontWeights.Normal);
            digit.TextTrimming = TextTrimming.None;
            digit.HorizontalAlignment = HorizontalAlignment.Center;
            digit.VerticalAlignment = VerticalAlignment.Center;
            var disc = new Border { Width = cell, Height = cell, CornerRadius = new CornerRadius(cell / 2), Child = digit };
            if (day >= 1 && day <= count)
            {
                digit.Text = day.ToString(c);
                if (day == today.Day)
                {
                    digit.FontWeight = FontWeights.Bold;
                    digit.SetResourceReference(TextBlock.ForegroundProperty, "Brush.AccentText");
                    disc.SetResourceReference(Border.BackgroundProperty, "Brush.Accent");
                }
            }
            _days.Children.Add(disc);
        }
    }

    // ---------- events (Medium) ----------
    private async Task FetchAsync()
    {
        _fetching = true;
        _lastFetch = DateTime.Now; // also on failure: the next try is a full interval away
        try
        {
            var from = DateTime.Today;
            var res = await CalendarService.GetEventsAsync(from, from.AddDays(UpcomingDays + 1));
            if (_disposed) return;
            _all = res.Events;
            _error = res.Error;
        }
        catch (Exception ex)
        {
            if (_disposed) return;
            _all = null;
            _error = ex.Message;
        }
        finally { _fetching = false; }
        ShowEvents(DateTime.Now);
        UpdateName(DateTime.Now);
    }

    private List<CalendarEvent> Upcoming(DateTime now) =>
        _all == null ? new() : _all.Where(e => e.AllDay ? e.Covers(now.Date) || e.Start.Date > now.Date : e.End > now || (e.End <= e.Start && e.Start >= now))
                                   .Where(e => e.Start.Date <= now.Date.AddDays(UpcomingDays))
                                   .Take(MaxEvents).ToList();

    private void ShowEvents(DateTime now)
    {
        if (!IsMedium || (_all == null && _error == null)) return; // not loaded yet: leave the space empty
        _events.Children.Clear();

        if (!string.IsNullOrEmpty(_error) && (_all == null || _all.Count == 0))
        {
            var err = Label(11.5, FontWeights.Normal, "Brush.SecondaryText");
            err.Text = Loc.T(_error);
            err.TextWrapping = TextWrapping.Wrap;
            err.TextTrimming = TextTrimming.CharacterEllipsis;
            err.MaxHeight = 120;
            _events.Children.Add(err);
            return;
        }

        var list = Upcoming(now);
        if (list.Count == 0)
        {
            var none = Label(12, FontWeights.Normal, "Brush.SecondaryText");
            none.Text = Loc.T("No upcoming events");
            _events.Children.Add(none);
            return;
        }

        foreach (var e in list)
        {
            var row = new Grid { Margin = new Thickness(0, 0, 0, 10) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var mark = new Border { CornerRadius = new CornerRadius(1.5) };
            mark.SetResourceReference(Border.BackgroundProperty, "Brush.Accent");
            row.Children.Add(mark);

            var text = new StackPanel { Margin = new Thickness(8, 0, 0, 0) };
            var title = Label(12.5, FontWeights.SemiBold);
            title.Text = e.Subject;
            var when = Label(11, FontWeights.Normal, "Brush.SecondaryText");
            when.Text = When(e, now);
            text.Children.Add(title);
            text.Children.Add(when);
            Grid.SetColumn(text, 1);
            row.Children.Add(text);
            _events.Children.Add(row);
        }
    }

    private static string When(CalendarEvent e, DateTime now)
    {
        var c = CultureInfo.CurrentCulture;
        var day = e.AllDay && e.Covers(now.Date) ? now.Date : e.Start.Date;
        string dayText = day == now.Date ? Loc.T("Today")
                       : day == now.Date.AddDays(1) ? Loc.T("Tomorrow")
                       : day.ToString("dddd", c);
        if (e.AllDay) return dayText + ", " + Loc.T("All day");
        string time = SettingsStore.Current.Clock24Hour ? e.Start.ToString("HH:mm", c) : e.Start.ToString("h:mm tt", c);
        return dayText + ", " + time;
    }

    private void UpdateName(DateTime now)
    {
        var next = IsMedium ? Upcoming(now).FirstOrDefault() : null;
        AccessibleName = next == null
            ? Loc.F("Calendar widget, {0}", _date)
            : Loc.F("Calendar widget, {0}. Next: {1}, {2}", _date, next.Subject, When(next, now));
    }
}

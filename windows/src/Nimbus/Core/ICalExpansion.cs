using System.IO;
using Ical.Net;
using Ical.Net.CalendarComponents;
using Ical.Net.DataTypes;
using Ical.Net.Evaluation;
using IcalEvent = Ical.Net.CalendarComponents.CalendarEvent; // Nimbus.Core has its own CalendarEvent

namespace Nimbus.Core;

/// <summary>One event occurrence read from a feed, in local time.</summary>
public sealed record ICalItem(string Subject, DateTime Start, DateTime End, bool AllDay, string Location);

/// <summary>A feed's occurrences in a date range, and the reason some or all are missing (a Loc key), or null.</summary>
public sealed record ICalExpansionResult(List<ICalItem> Items, string Error);

/// <summary>
/// A parsed feed that is safe to expand. Two kinds of repeating component have been taken out:
/// those repeating every second or minute, because Ical.Net walks every repetition from the event's start to the
/// requested date before returning anything, and that walk can't be interrupted (from 1900 that is billions of steps);
/// and those whose rule never produces a date, because Ical.Net merges every event's occurrences into one ordered
/// list, so one such rule would otherwise fail the whole feed. Only <see cref="ICalExpansion.Parse"/> makes one.
/// </summary>
public sealed class ICalParsed
{
    internal ICalParsed(Calendar calendar, bool droppedTooFrequent, bool droppedNeverHappens)
    {
        Calendar = calendar;
        DroppedTooFrequent = droppedTooFrequent;
        DroppedNeverHappens = droppedNeverHappens;
    }

    public Calendar Calendar { get; }
    public bool DroppedTooFrequent { get; }
    public bool DroppedNeverHappens { get; }
}

/// <summary>
/// Turns a feed's repeating events into occurrences with limits, so a hostile or broken feed can't keep the calendar
/// waiting forever: a rule that never matches stops after <see cref="MaxUnmatchedIncrements"/> empty
/// steps, at most <see cref="MaxOccurrences"/> are returned, and <see cref="ExpandAsync"/> gives up after its timeout.
/// Plain C# with Ical.Net (no WPF) so the tests can link it.
/// </summary>
public static class ICalExpansion
{
    /// <summary>Steps of a repeat rule that may pass without an occurrence before the rule is given up on.</summary>
    public const int MaxUnmatchedIncrements = 1000;
    /// <summary>Occurrences kept per feed and range; far more than the popup's six weeks need.</summary>
    public const int MaxOccurrences = 500;
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);

    // English texts, translated with Loc.T where they are shown.
    public const string NeverHappensMessage = "A repeating event in this calendar never happens, so some events may be missing.";
    public const string TooSlowMessage = "This calendar took too long to read, so its events aren't shown.";
    public const string TooFrequentMessage = "Events that repeat every minute or second aren't shown.";

    // Ical.Net 5.2.4: Calendar.GetOccurrences(CalDateTime? startTime, EvaluationOptions? options); with
    // MaxUnmatchedIncrementsLimit set, a rule that goes that many steps without a date throws
    // EvaluationLimitExceededException (Ical.Net/Evaluation/EvaluationOptions.cs at tag v5.2.4).
    private static EvaluationOptions Options() => new() { MaxUnmatchedIncrementsLimit = MaxUnmatchedIncrements };

    /// <summary>
    /// <see cref="Parse"/> on a worker thread, bounded by <paramref name="timeout"/> (throws TimeoutException; the worker
    /// finishes on its own, since parsing is bounded by the download size and the step limit).
    /// </summary>
    public static Task<ICalParsed> ParseAsync(string text, TimeSpan timeout) => Task.Run(() => Parse(text)).WaitAsync(timeout);

    /// <summary>
    /// Parses feed text and takes out components that can't be expanded safely (see <see cref="ICalParsed"/>). Throws
    /// InvalidDataException when it isn't iCal, and Ical.Net's errors when it is broken. Not thread-safe on the result:
    /// call it before the calendar is shared.
    /// </summary>
    public static ICalParsed Parse(string text)
    {
        if (text == null || !text.Contains("BEGIN:VCALENDAR", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("not an iCal feed");
        var cal = Calendar.Load(text);
        var repeating = cal.Children.OfType<IRecurringComponent>().Where(c => Rules(c).Any()).ToList();
        var tooFrequent = repeating.Where(IsTooFrequent).ToList();
        var neverHappens = repeating.Except(tooFrequent).Where(NeverHappens).ToList();
        foreach (var c in tooFrequent.Concat(neverHappens)) cal.Children.Remove(c);
        return new ICalParsed(cal, tooFrequent.Count > 0, neverHappens.Count > 0);
    }

    // Every RRULE, read the way Ical.Net's obsolete RecurrenceRules getter reads them (the newer RecurrenceRule
    // property only shows the first, and a feed may carry several).
    private static IEnumerable<RecurrencePattern> Rules(IRecurringComponent c) =>
        c.Properties.GetMany<RecurrencePattern>("RRULE").Where(r => r != null);

    private static bool IsTooFrequent(IRecurringComponent c) =>
        Rules(c).Any(r => r.Frequency is FrequencyType.Secondly or FrequencyType.Minutely);

    /// <summary>True when the component's first occurrence can't be found within the step limit (or before the year 9999).</summary>
    private static bool NeverHappens(IRecurringComponent c)
    {
        try { return !c.GetOccurrences(null, Options()).Any(); }
        catch (EvaluationException) { return true; }
    }

    /// <summary>
    /// <see cref="Expand"/> on a worker thread, bounded by <paramref name="timeout"/>: on timeout the result is an error
    /// and the worker is asked to stop at its next occurrence (it can't be stopped inside Ical.Net's own walk).
    /// </summary>
    public static async Task<ICalExpansionResult> ExpandAsync(ICalParsed feed, DateTime from, DateTime to, TimeSpan timeout)
    {
        var cts = new CancellationTokenSource();
        var work = Task.Run(() => Expand(feed, from, to, cts.Token));
        try { return await work.WaitAsync(timeout).ConfigureAwait(false); }
        catch (TimeoutException)
        {
            cts.Cancel();
            _ = work.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted); // observed, never rethrown
            return new ICalExpansionResult(new(), TooSlowMessage);
        }
    }

    /// <summary>The feed's event occurrences that start before <paramref name="to"/> and end at or after <paramref name="from"/>.</summary>
    public static ICalExpansionResult Expand(ICalParsed feed, DateTime from, DateTime to, CancellationToken token = default)
    {
        var items = new List<ICalItem>();
        string error = feed.DroppedNeverHappens ? NeverHappensMessage : feed.DroppedTooFrequent ? TooFrequentMessage : null;
        try
        {
            foreach (var o in feed.Calendar.GetOccurrences(new CalDateTime(DateTime.SpecifyKind(from, DateTimeKind.Unspecified)), Options()))
            {
                token.ThrowIfCancellationRequested();
                var start = Local(o.Period.StartTime);
                if (start >= to) break; // occurrences come in start order
                if (o.Source is not IcalEvent ev || ev.Status == "CANCELLED") continue;
                // An occurrence's period usually carries a duration rather than an end, so EndTime alone is null and
                // every event would look zero-length; EffectiveEndTime is the end either way.
                var endTime = o.Period.EffectiveEndTime;
                var end = endTime == null ? start : Local(endTime);
                if (end < from) continue;
                items.Add(new ICalItem(string.IsNullOrWhiteSpace(ev.Summary) ? "(No title)" : ev.Summary.Trim(),
                    start, end, !o.Period.StartTime.HasTime, ev.Location));
                if (items.Count >= MaxOccurrences) break;
            }
        }
        catch (EvaluationException)
        {
            // A rule that had dates near its start but none for MaxUnmatchedIncrements steps later on
            // (EvaluationLimitExceededException), or that ran out of calendar at the year 9999
            // (EvaluationOutOfRangeException). Parse removed rules with no dates at all. What was found before is
            // still in start order, so it is kept.
            error = NeverHappensMessage;
        }
        return new ICalExpansionResult(items, error);
    }

    private static DateTime Local(CalDateTime d) =>
        d.TzId == null ? d.Value : d.AsUtc.ToLocalTime(); // floating and all-day values are already local wall-clock
}

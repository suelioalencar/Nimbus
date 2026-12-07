using System.Net;
using System.Net.Http;
using Nimbus.Core;
using Xunit;

namespace Nimbus.Tests;

/// <summary>
/// A calendar link is untrusted input: an oversized body or a repeat rule that never (or too often) matches must end
/// in an error the popup can show, never in a hang or an unbounded buffer.
/// </summary>
public class ICalTests
{
    // Each test that could hang waits at most this long, so a regression fails instead of stalling the run.
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(2);

    private static string Feed(params string[] events)
    {
        var lines = new List<string> { "BEGIN:VCALENDAR", "VERSION:2.0", "PRODID:-//Nimbus tests//EN" };
        foreach (var e in events) lines.AddRange(e.Split('|'));
        lines.Add("END:VCALENDAR");
        return string.Join("\r\n", lines) + "\r\n";
    }

    private static string Event(string uid, string start, string end, string summary, string rrule = null) =>
        "BEGIN:VEVENT|UID:" + uid + "|DTSTAMP:20260101T000000Z|DTSTART:" + start + "|DTEND:" + end + "|SUMMARY:" + summary
        + (rrule == null ? "" : "|RRULE:" + rrule) + "|END:VEVENT";

    /// <summary>Parses and expands as the app does, all inside <see cref="Deadline"/>, so a hang fails the test.</summary>
    private static Task<ICalExpansionResult> ExpandWithin(string text, DateTime from, DateTime to) =>
        Task.Run(() => ICalExpansion.ExpandAsync(ICalExpansion.Parse(text), from, to, TimeSpan.FromSeconds(30))).WaitAsync(Deadline);

    private static readonly DateTime March1 = new(2026, 3, 1), April12 = new(2026, 4, 12);

    // ---------- recurrence limits ----------

    [Fact]
    public async Task A_rule_that_never_matches_ends_quickly_with_an_error()
    {
        // February 30th never comes, and there is no COUNT or UNTIL.
        var res = await ExpandWithin(Feed(Event("never@test", "20260101T090000", "20260101T100000", "Never",
            "FREQ=YEARLY;BYMONTH=2;BYMONTHDAY=30")), March1, April12);
        Assert.Equal(ICalExpansion.NeverHappensMessage, res.Error);
        Assert.Empty(res.Items);
    }

    [Fact]
    public async Task An_hourly_rule_that_never_matches_is_given_up_on_by_the_step_limit()
    {
        // A yearly rule runs out of calendar (year 9999) in a few thousand steps; an hourly one would take tens of
        // millions, so only the unmatched-step limit ends it in time.
        var res = await ExpandWithin(Feed(Event("hourly@test", "20260101T090000", "20260101T100000", "Never hourly",
            "FREQ=HOURLY;BYMONTH=2;BYMONTHDAY=30")), March1, April12);
        Assert.Equal(ICalExpansion.NeverHappensMessage, res.Error);
        Assert.Empty(res.Items);
    }

    [Fact]
    public async Task A_rule_that_never_matches_does_not_hide_the_other_events()
    {
        // Ical.Net merges every event's occurrences into one list, so the bad rule is taken out first.
        var res = await ExpandWithin(Feed(
            Event("once@test", "20260303T100000", "20260303T110000", "Dentist"),
            Event("never@test", "20260101T090000", "20260101T100000", "Never", "FREQ=HOURLY;BYMONTH=2;BYMONTHDAY=30"),
            Event("weekly@test", "20260105T090000", "20260105T093000", "Stand-up", "FREQ=WEEKLY")), March1, April12);
        Assert.Equal(ICalExpansion.NeverHappensMessage, res.Error);
        Assert.DoesNotContain(res.Items, i => i.Subject == "Never");
        Assert.Contains(res.Items, i => i.Subject == "Dentist");
        Assert.Equal(6, res.Items.Count(i => i.Subject == "Stand-up")); // Mondays 2 March to 6 April
    }

    [Fact]
    public async Task Expansion_that_outlasts_its_timeout_returns_an_error()
    {
        // A zero timeout stands in for a feed too slow to expand: the caller still gets a result, not a wait.
        var feed = ICalExpansion.Parse(Feed(Event("daily@test", "19900101T080000", "19900101T081500", "Pills", "FREQ=DAILY")));
        var res = await ICalExpansion.ExpandAsync(feed, new DateTime(2026, 1, 1), new DateTime(2028, 1, 1), TimeSpan.Zero)
            .WaitAsync(Deadline);
        Assert.Equal(ICalExpansion.TooSlowMessage, res.Error);
        Assert.Empty(res.Items);
    }

    [Fact]
    public async Task An_event_repeating_every_second_since_1900_is_left_out_without_walking_it()
    {
        var text = Feed(
            Event("secondly@test", "19000101T000000", "19000101T000001", "Every second", "FREQ=SECONDLY"),
            Event("minutely@test", "19000101T000000", "19000101T000100", "Every minute", "FREQ=MINUTELY;INTERVAL=1"),
            Event("once@test", "20260303T100000", "20260303T110000", "Dentist"));
        var res = await ExpandWithin(text, March1, April12);
        Assert.Equal(ICalExpansion.TooFrequentMessage, res.Error);
        var only = Assert.Single(res.Items);
        Assert.Equal("Dentist", only.Subject); // the rest of the calendar still shows
        Assert.True(ICalExpansion.Parse(text).DroppedTooFrequent);
    }

    [Fact]
    public async Task A_weekly_event_still_yields_its_occurrences()
    {
        // Monday 5 January 2026, every week: four Mondays fall in [2 March, 30 March).
        var text = Feed(Event("weekly@test", "20260105T090000", "20260105T093000", "Stand-up", "FREQ=WEEKLY"));
        var feed = ICalExpansion.Parse(text);
        Assert.False(feed.DroppedTooFrequent);
        Assert.False(feed.DroppedNeverHappens);
        var res = await ExpandWithin(text, new DateTime(2026, 3, 2), new DateTime(2026, 3, 30));
        Assert.Null(res.Error);
        Assert.Equal(new[] { 2, 9, 16, 23 }, res.Items.Select(i => i.Start.Day));
        Assert.All(res.Items, i =>
        {
            Assert.Equal("Stand-up", i.Subject);
            Assert.Equal(new TimeSpan(9, 0, 0), i.Start.TimeOfDay);
            Assert.Equal(TimeSpan.FromMinutes(30), i.End - i.Start);
            Assert.False(i.AllDay);
        });
    }

    [Fact]
    public async Task Occurrences_per_feed_are_capped()
    {
        var res = await ExpandWithin(Feed(Event("daily@test", "20260101T080000", "20260101T081500", "Pills", "FREQ=DAILY")),
            new DateTime(2026, 1, 1), new DateTime(2028, 1, 1));
        Assert.Null(res.Error);
        Assert.Equal(ICalExpansion.MaxOccurrences, res.Items.Count);
        Assert.Equal(new DateTime(2026, 1, 1, 8, 0, 0), res.Items[0].Start); // the earliest ones are the ones kept
    }

    [Fact]
    public void Text_that_is_not_a_calendar_is_refused()
    {
        Assert.Throws<InvalidDataException>(() => ICalExpansion.Parse("<html>Sign in</html>"));
    }

    // ---------- download size limit ----------

    /// <summary>A body of <paramref name="length"/> bytes produced as it is read, with no Content-Length.</summary>
    private sealed class EndlessishStream(long length) : Stream
    {
        private long _left = length;
        public override bool CanRead => true;
        public override bool CanSeek => false; // so StreamContent can't work out a Content-Length
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count)
        {
            int n = (int)Math.Min(count, _left);
            Array.Fill(buffer, (byte)'A', offset, n);
            _left -= n;
            return n;
        }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class FakeHandler(Func<HttpContent> content) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content(), RequestMessage = request });
    }

    private const long ElevenMb = 11L * 1024 * 1024;

    [Fact]
    public async Task A_streamed_11_MB_feed_is_refused_as_too_large()
    {
        using var http = ICalDownload.CreateClient(new FakeHandler(() => new StreamContent(new EndlessishStream(ElevenMb))));
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => http.GetStringAsync("https://calendar.test/feed.ics").WaitAsync(Deadline));
        Assert.True(ICalDownload.IsTooLarge(ex), ex.GetType().Name + ": " + ex.Message);
    }

    [Fact]
    public async Task An_11_MB_feed_with_a_length_is_refused_as_too_large()
    {
        using var http = ICalDownload.CreateClient(new FakeHandler(() => new ByteArrayContent(new byte[ElevenMb])));
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => http.GetStringAsync("https://calendar.test/feed.ics").WaitAsync(Deadline));
        Assert.True(ICalDownload.IsTooLarge(ex), ex.GetType().Name + ": " + ex.Message);
    }

    [Fact]
    public async Task A_feed_under_the_limit_downloads()
    {
        using var http = ICalDownload.CreateClient(new FakeHandler(() => new StreamContent(new EndlessishStream(ICalDownload.MaxBytes - 1))));
        string text = await http.GetStringAsync("https://calendar.test/feed.ics").WaitAsync(Deadline);
        Assert.Equal(ICalDownload.MaxBytes - 1, text.Length);
    }

    [Fact]
    public void Other_download_failures_are_not_called_too_large()
    {
        Assert.False(ICalDownload.IsTooLarge(new HttpRequestException("refused", null, HttpStatusCode.NotFound)));
        Assert.False(ICalDownload.IsTooLarge(new TaskCanceledException()));
        Assert.False(ICalDownload.IsTooLarge(new InvalidDataException("not an iCal feed")));
    }

    [Fact]
    public void The_client_has_the_10_MB_limit()
    {
        using var http = ICalDownload.CreateClient();
        Assert.Equal(10 * 1024 * 1024, http.MaxResponseContentBufferSize);
        Assert.Equal(TimeSpan.FromSeconds(25), http.Timeout);
    }
}

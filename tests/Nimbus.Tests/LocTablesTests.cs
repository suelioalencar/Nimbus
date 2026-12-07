using System.Reflection;
using System.Text.RegularExpressions;
using Nimbus.Core;
using Xunit;

namespace Nimbus.Tests;

/// <summary>
/// Text added by recent changes must be in every language table, with the same placeholders as the English key (a
/// missing {1} would drop a value, an extra one would throw in string.Format). Each change adds its keys below.
/// </summary>
public class LocTablesTests
{
    private static readonly string Ellipsis = ((char)0x2026).ToString(); // as in WidgetHost.EditWidgetsText

    public static readonly string[] NewKeys =
    {
        // Shelf
        "Shelf", "Shelf: drag files here to hold them", "Clear",
        "Remove everything from the Shelf. The files themselves are kept.",
        "Hide Shelf (Esc)", "Hide Shelf", "Files on the Shelf", "Drop files here",
        "The Shelf holds links to your files while you switch apps. Nothing is copied or moved.",
        "Drag all", "Drag every file on the Shelf to another place", "1 item", "{0} items", "Missing",
        "{0} (missing: it was moved, renamed or deleted)", "{0}, missing",
        "Enter opens it. Delete removes it from the Shelf; the file itself is kept.",
        "Open", "Show in File Explorer", "Copy", "Remove from Shelf",
        "SHELF", "Shelf: a place to hold files while you gather them",
        "Drop files on the Shelf, switch apps, then drag them all out together. It keeps links only: nothing is copied or moved. Open it from a hot corner or a keyboard shortcut (Shortcuts page: Show or hide the Shelf).",
        "Show a tab at the right edge of the screen; drag files onto it to open the Shelf",
        "Show or hide the Shelf",

        // widgets
        "Edit Widgets" + Ellipsis, "Small", "Medium", "Remove", "Battery", "No battery", "CPU", "Memory",
        "Charging", "Plugged in", "Low battery", "On battery", "{0} h {1} min left", "No upcoming events",
        "Today", "Tomorrow", "All day", "{0:0.0} of {1:0.0} GB", "{0} processes",
        "Clock widget, {0}, {1}", "Calendar widget, {0}", "Calendar widget, {0}. Next: {1}, {2}",
        "Battery widget, {0} percent, {1}", "Battery widget, no battery",
        "System stats widget, CPU {0} percent, memory {1} percent", "System stats widget, memory {0} percent",
        "WIDGETS", "Show widgets on the desktop",
        "Widgets sit behind your windows and never take the keyboard focus. Drag one to move it; right-click it to change its size or remove it.",
        "Put every widget back at the top right of the main display", "Reset positions",
        "Clock", "Calendar", "System Stats", "{0} widget size", "Show or hide widgets",

        // calendar link limits (ICalDownload, ICalExpansion)
        "This calendar is larger than 10 MB.",
        "A repeating event in this calendar never happens, so some events may be missing.",
        "This calendar took too long to read, so its events aren't shown.",
        "Events that repeat every minute or second aren't shown.",

        // battery popup: battery saver row (BatteryPopup.SaverLabel, SaverHint)
        "Battery saver", "Turn on or off in Windows Settings",
        // settings: clock in the middle of the menu bar (SettingsWindow ClockCentered)
        "Show the clock in the middle of the menu bar",
        // settings: Efficiency mode (SettingsWindow EfficiencyModeBox)
        "Efficiency mode", "With Energy Saver", "Always", EfficiencyHint,
    };

    public const string EfficiencyHint =
        "Uses less power: Nimbus checks the battery, network and windows less often, refreshes widgets less often, skips window animations and asks Windows to run it on its most efficient cores. With Energy Saver turns it on whenever Windows' Energy Saver is on.";

    [Fact]
    public void The_calendar_limit_texts_are_the_ones_the_code_shows()
    {
        // The key list repeats the English text; the code's constants must match it word for word, or Loc.T misses.
        Assert.Contains(ICalDownload.TooLargeMessage, NewKeys);
        Assert.Contains(ICalExpansion.NeverHappensMessage, NewKeys);
        Assert.Contains(ICalExpansion.TooSlowMessage, NewKeys);
        Assert.Contains(ICalExpansion.TooFrequentMessage, NewKeys);
    }

    /// <summary>Every language table (Loc.Languages lists the same 15; Loc itself needs WPF, so they are found by name here).</summary>
    public static IEnumerable<object[]> Tables() =>
        new[] { "De", "Es", "Fr", "Hi", "Id", "It", "Ja", "Ko", "Nl", "Pl", "PtBr", "Ru", "Tr", "Vi", "Zh" }.Select(n => new object[] { n });

    private static Dictionary<string, string> Table(string name)
    {
        var type = typeof(ICalDownload).Assembly.GetType("Nimbus.Core.Loc" + name, throwOnError: true);
        var field = type.GetField("Strings", BindingFlags.Public | BindingFlags.Static);
        // A key written twice throws here (the table is a collection initializer), which fails the test as it should.
        return (Dictionary<string, string>)field.GetValue(null);
    }

    private static readonly Regex Placeholder = new(@"\{\d+(:[^}]*)?\}", RegexOptions.Compiled);

    private static List<string> Placeholders(string s) =>
        Placeholder.Matches(s).Select(m => m.Value).OrderBy(v => v, StringComparer.Ordinal).ToList();

    [Fact]
    public void The_key_list_has_no_duplicates()
    {
        Assert.Equal(NewKeys.Length, NewKeys.Distinct(StringComparer.Ordinal).Count());
    }

    [Theory]
    [MemberData(nameof(Tables))]
    public void Every_new_key_is_translated(string name)
    {
        var table = Table(name);
        var missing = NewKeys.Where(k => !table.ContainsKey(k)).ToList();
        Assert.True(missing.Count == 0, $"Loc{name} is missing {missing.Count}: " + string.Join(" | ", missing));
    }

    [Theory]
    [MemberData(nameof(Tables))]
    public void Translations_keep_the_placeholders(string name)
    {
        var table = Table(name);
        var wrong = NewKeys.Where(k => table.TryGetValue(k, out var v) && !Placeholders(k).SequenceEqual(Placeholders(v))).ToList();
        Assert.True(wrong.Count == 0, $"Loc{name} changes the placeholders of: " + string.Join(" | ", wrong));
    }

    [Theory]
    [MemberData(nameof(Tables))]
    public void Translations_are_not_empty(string name)
    {
        var table = Table(name);
        var empty = NewKeys.Where(k => table.TryGetValue(k, out var v) && string.IsNullOrWhiteSpace(v)).ToList();
        Assert.Empty(empty);
    }
}

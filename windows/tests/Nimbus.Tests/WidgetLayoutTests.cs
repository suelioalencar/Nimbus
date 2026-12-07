using Nimbus.Widgets;
using Xunit;

namespace Nimbus.Tests;

/// <summary>The pure placement maths behind desktop widgets: grid snap, clamping, fractions and default spots.</summary>
public class WidgetLayoutTests
{
    private const double Eps = 1e-9;

    // A 1920 x 1080 display with a 40 px bar at the bottom, at 100 % and at 150 % scaling (the same pixels, fewer DIPs).
    private static readonly LayoutRect Work100 = new(0, 0, 1920, 1040);
    private static readonly LayoutRect Work150 = new(0, 0, 1920 / 1.5, 1040 / 1.5);
    // A second display to the right of the first, so the work area does not start at 0,0.
    private static readonly LayoutRect Right150 = new(1920 / 1.5, 24 / 1.5, 2560 / 1.5, 1400 / 1.5);

    // ---------- snap ----------
    [Theory]
    [InlineData(0, 0)]
    [InlineData(3.9, 0)]
    [InlineData(4, 8)]
    [InlineData(12, 16)]
    [InlineData(17, 16)]
    [InlineData(-5, -8)]
    [InlineData(800, 800)]
    public void Snap_rounds_to_the_8_dip_grid(double value, double expected)
    {
        Assert.Equal(expected, WidgetLayout.Snap(value), 9);
    }

    [Fact]
    public void Snap_point_is_relative_to_the_work_area_origin()
    {
        var wa = new LayoutRect(4, 10, 1000, 800);
        var p = WidgetLayout.Snap(new LayoutPoint(13, 21), wa);
        Assert.Equal(12, p.X, 9);   // 4 + Snap(9)
        Assert.Equal(18, p.Y, 9);   // 10 + Snap(11)
    }

    // ---------- clamp ----------
    [Fact]
    public void Clamp_keeps_a_widget_inside_the_work_area()
    {
        var size = new LayoutSize(170, 170);
        var right = WidgetLayout.ClampToWorkArea(new LayoutPoint(1900, 1000), size, Work100);
        Assert.Equal(1920 - 170, right.X, 9);
        Assert.Equal(1040 - 170, right.Y, 9);

        var left = WidgetLayout.ClampToWorkArea(new LayoutPoint(-50, -3), size, Work100);
        Assert.Equal(0, left.X, 9);
        Assert.Equal(0, left.Y, 9);

        var inside = WidgetLayout.ClampToWorkArea(new LayoutPoint(300, 200), size, Work100);
        Assert.Equal(new LayoutPoint(300, 200), inside);
    }

    [Fact]
    public void Clamp_pins_a_widget_larger_than_the_work_area_to_its_top_left()
    {
        var wa = new LayoutRect(100, 50, 200, 120);
        var p = WidgetLayout.ClampToWorkArea(new LayoutPoint(400, 400), new LayoutSize(360, 170), wa);
        Assert.Equal(100, p.X, 9);
        Assert.Equal(50, p.Y, 9);
    }

    // ---------- fractions ----------
    [Theory]
    [InlineData(0, 0)]
    [InlineData(0.25, 0.5)]
    [InlineData(0.731, 0.0625)]
    [InlineData(1, 1)]
    public void Fractions_round_trip_at_100_and_150_percent(double fx, double fy)
    {
        foreach (var wa in new[] { Work100, Work150, Right150 })
        {
            var p = WidgetLayout.ToPixels(fx, fy, wa);
            var (x, y) = WidgetLayout.FromPixels(p, wa);
            Assert.Equal(fx, x, 9);
            Assert.Equal(fy, y, 9);
        }
    }

    [Fact]
    public void A_fraction_lands_on_the_same_device_pixel_at_any_scaling()
    {
        var px100 = WidgetLayout.ToPixels(0.4, 0.3, Work100);
        var dip150 = WidgetLayout.ToPixels(0.4, 0.3, Work150);
        Assert.Equal(px100.X, dip150.X * 1.5, 6);
        Assert.Equal(px100.Y, dip150.Y * 1.5, 6);
    }

    [Fact]
    public void FromPixels_clamps_to_0_1_and_survives_an_empty_work_area()
    {
        var (x, y) = WidgetLayout.FromPixels(new LayoutPoint(5000, -10), Work100);
        Assert.Equal(1, x, 9);
        Assert.Equal(0, y, 9);
        Assert.Equal((0d, 0d), WidgetLayout.FromPixels(new LayoutPoint(10, 10), new LayoutRect(0, 0, 0, 0)));
    }

    [Fact]
    public void MoveTo_stores_a_snapped_clamped_position_that_Bounds_gives_back()
    {
        var p = new WidgetPlacement { Kind = "Clock", Size = "Small" };
        WidgetLayout.MoveTo(p, new LayoutPoint(Right150.X + 101, Right150.Y + 59), Right150);
        var b = WidgetLayout.Bounds(p, Right150);
        Assert.Equal(Right150.X + 104, b.X, 6);
        Assert.Equal(Right150.Y + 56, b.Y, 6);
        Assert.Equal(170, b.Width, 9);

        WidgetLayout.MoveTo(p, new LayoutPoint(99999, 99999), Right150);
        b = WidgetLayout.Bounds(p, Right150);
        Assert.Equal(Right150.Right - 170, b.X, 6);
        Assert.Equal(Right150.Bottom - 170, b.Y, 6);
    }

    [Fact]
    public void Bounds_pulls_a_widget_back_inside_a_smaller_display()
    {
        // Saved near the bottom-right corner of a big display, shown on a small one: still fully visible.
        var p = new WidgetPlacement { Kind = "Calendar", Size = "Medium", X = 0.95, Y = 0.95 };
        var small = new LayoutRect(0, 0, 1024, 700);
        var b = WidgetLayout.Bounds(p, small);
        Assert.True(b.X >= small.X && b.Right <= small.Right + Eps);
        Assert.True(b.Y >= small.Y && b.Bottom <= small.Bottom + Eps);
    }

    // ---------- sizes ----------
    [Fact]
    public void SizeOf_gives_the_fixed_sizes()
    {
        Assert.Equal(new LayoutSize(170, 170), WidgetLayout.SizeOf("Clock", "Small"));
        Assert.Equal(new LayoutSize(360, 170), WidgetLayout.SizeOf("Calendar", "Medium"));
        Assert.Equal(new LayoutSize(170, 170), WidgetLayout.SizeOf("Stats", "Huge"));
        Assert.Equal(new LayoutSize(170, 170), WidgetLayout.SizeOf("Battery", null));
    }

    [Fact]
    public void Kinds_and_sizes_are_recognised()
    {
        Assert.True(WidgetLayout.IsKnownKind("Battery"));
        Assert.True(WidgetLayout.IsKnownKind("Weather"));
        Assert.False(WidgetLayout.IsKnownKind("Toaster"));
        Assert.False(WidgetLayout.IsKnownKind(null));
        Assert.Equal("Medium", WidgetLayout.NormalizeSize("Medium"));
        Assert.Equal("Small", WidgetLayout.NormalizeSize("Large"));
    }

    // ---------- default placement ----------
    [Fact]
    public void The_first_default_sits_at_the_top_right()
    {
        var p = WidgetLayout.DefaultFor("Clock", new List<WidgetPlacement>(), Work150);
        var b = WidgetLayout.Bounds(p, Work150);
        Assert.Equal("Clock", p.Kind);
        Assert.Equal("Small", p.Size);
        Assert.Equal(Work150.Right - WidgetLayout.Margin, b.Right, 6);
        Assert.Equal(Work150.Y + WidgetLayout.Margin, b.Y, 6);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void Defaults_never_overlap_and_stay_inside(int area)
    {
        var wa = new[] { Work100, Work150, Right150 }[area];
        var placed = new List<WidgetPlacement>();
        string[] kinds = { "Clock", "Calendar", "Battery", "Stats", "Clock", "Calendar", "Stats", "Battery" };
        for (int i = 0; i < kinds.Length; i++)
            placed.Add(WidgetLayout.DefaultFor(kinds[i], placed, wa, i % 3 == 1 ? "Medium" : "Small"));

        var rects = placed.Select(p => WidgetLayout.Bounds(p, wa)).ToList();
        foreach (var r in rects)
        {
            Assert.True(r.X >= wa.X - Eps && r.Right <= wa.Right + Eps, $"{r} outside {wa}");
            Assert.True(r.Y >= wa.Y - Eps && r.Bottom <= wa.Bottom + Eps, $"{r} outside {wa}");
        }
        for (int i = 0; i < rects.Count; i++)
            for (int j = i + 1; j < rects.Count; j++)
                Assert.False(rects[i].Intersects(rects[j]), $"{rects[i]} overlaps {rects[j]}");
    }

    [Fact]
    public void A_default_on_a_full_display_still_lands_inside()
    {
        var tiny = new LayoutRect(0, 0, 400, 220);
        var placed = new List<WidgetPlacement>();
        for (int i = 0; i < 5; i++) placed.Add(WidgetLayout.DefaultFor("Stats", placed, tiny));
        foreach (var r in placed.Select(p => WidgetLayout.Bounds(p, tiny)))
            Assert.True(r.X >= -Eps && r.Right <= tiny.Right + Eps && r.Y >= -Eps && r.Bottom <= tiny.Bottom + Eps);
    }

    // ---------- screens ----------
    private static readonly List<LayoutScreen> Screens = new()
    {
        new LayoutScreen(@"\\.\DISPLAY2", false, Right150),
        new LayoutScreen(@"\\.\DISPLAY1", true, Work150),
    };

    [Fact]
    public void ResolveScreen_finds_the_named_display()
    {
        Assert.Equal(@"\\.\DISPLAY2", WidgetLayout.ResolveScreen(@"\\.\DISPLAY2", Screens)?.Name);
        Assert.Equal(@"\\.\DISPLAY2", WidgetLayout.ResolveScreen(@"\\.\display2", Screens)?.Name);
    }

    [Theory]
    [InlineData(@"\\.\DISPLAY7")]
    [InlineData("")]
    [InlineData(null)]
    public void ResolveScreen_falls_back_to_the_primary_display(string name)
    {
        Assert.Equal(@"\\.\DISPLAY1", WidgetLayout.ResolveScreen(name, Screens)?.Name);
    }

    [Fact]
    public void ResolveScreen_without_a_primary_uses_the_first_and_without_screens_gives_null()
    {
        var noPrimary = new List<LayoutScreen> { new("A", false, Work100), new("B", false, Work150) };
        Assert.Equal("A", WidgetLayout.ResolveScreen("C", noPrimary)?.Name);
        Assert.Null(WidgetLayout.ResolveScreen("A", new List<LayoutScreen>()));
    }
}

using Nimbus.Shell;
using Xunit;

namespace Nimbus.Tests;

public class HotCornerGeometryTests
{
    // Two monitors side by side: 1920x1080 at the origin and 2560x1440 to its right.
    private static readonly ScreenRect[] Screens = { new(0, 0, 1920, 1080), new(1920, 0, 4480, 1440) };

    [Theory]
    [InlineData(0, 0, "TL")]
    [InlineData(2, 2, "TL")]
    [InlineData(1919, 0, "TR")]
    [InlineData(0, 1079, "BL")]
    [InlineData(1919, 1079, "BR")]
    [InlineData(1920, 0, "TL")]      // the second monitor's own corners count too
    [InlineData(4479, 1439, "BR")]
    public void Finds_the_corner(int x, int y, string corner) =>
        Assert.Equal(corner, HotCornerGeometry.CornerAt(x, y, Screens, 2).Corner);

    [Theory]
    [InlineData(3, 0)]       // just past the corner along the top edge
    [InlineData(960, 540)]
    [InlineData(1919, 540)]
    [InlineData(-50, -50)]   // outside every screen
    public void No_corner_elsewhere(int x, int y) =>
        Assert.Null(HotCornerGeometry.CornerAt(x, y, Screens, 2).Corner);

    [Fact]
    public void Reports_the_screen_the_pointer_is_on()
    {
        var hit = HotCornerGeometry.CornerAt(3000, 700, Screens, 2);
        Assert.Equal(Screens[1], hit.Screen);
    }

    [Theory]
    [InlineData(0, 0, false)]
    [InlineData(40, 40, false)]     // still within reach of the corner
    [InlineData(41, 0, true)]       // 41 px along the top edge is far enough (either axis counts, as before)
    [InlineData(41, 41, true)]
    [InlineData(960, 540, true)]
    public void Far_from_corners(int x, int y, bool far) =>
        Assert.Equal(far, HotCornerGeometry.FarFromCorners(x, y, Screens[0], 40));

    [Fact]
    public void Near_an_edge_is_cheap_to_rule_out()
    {
        Assert.False(HotCornerGeometry.NearAnyEdge(960, 540, Screens, 2));
        Assert.True(HotCornerGeometry.NearAnyEdge(960, 1, Screens, 2));
        Assert.True(HotCornerGeometry.NearAnyEdge(1918, 540, Screens, 2));
    }
}

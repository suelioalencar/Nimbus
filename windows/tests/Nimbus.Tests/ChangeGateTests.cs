using Nimbus.Core;
using Xunit;

namespace Nimbus.Tests;

public class ChangeGateTests
{
    private static readonly DateTime T0 = new(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Reads_the_first_time()
    {
        var g = new ChangeGate(TimeSpan.FromSeconds(30));
        Assert.True(g.ShouldRead(T0));
    }

    [Fact]
    public void Skips_until_something_changes()
    {
        var g = new ChangeGate(TimeSpan.FromSeconds(30));
        g.Read(T0);
        Assert.False(g.ShouldRead(T0.AddSeconds(3)));
        g.Changed();
        Assert.True(g.ShouldRead(T0.AddSeconds(6)));
        g.Read(T0.AddSeconds(6));
        Assert.False(g.ShouldRead(T0.AddSeconds(9)));
    }

    [Fact]
    public void Reads_again_after_the_safety_interval_even_without_a_change()
    {
        var g = new ChangeGate(TimeSpan.FromSeconds(30));
        g.Read(T0);
        Assert.False(g.ShouldRead(T0.AddSeconds(29)));
        Assert.True(g.ShouldRead(T0.AddSeconds(30)));
    }

    [Fact]
    public void A_change_during_a_read_is_not_lost()
    {
        var g = new ChangeGate(TimeSpan.FromSeconds(30));
        var token = g.BeginRead();
        g.Changed();                 // arrives while the value is being read
        g.EndRead(token, T0);
        Assert.True(g.ShouldRead(T0.AddSeconds(1)));
    }

    [Fact]
    public void Clock_going_backwards_reads_again()
    {
        var g = new ChangeGate(TimeSpan.FromSeconds(30));
        g.Read(T0);
        Assert.True(g.ShouldRead(T0.AddMinutes(-5)));
    }
}

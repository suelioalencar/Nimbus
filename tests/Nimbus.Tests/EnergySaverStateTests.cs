using Nimbus.Core;
using Xunit;

namespace Nimbus.Tests;

/// <summary>How the battery menu reads Windows' Energy Saver state, and when a switch counts as taken.</summary>
public class EnergySaverStateTests
{
    [Theory]
    [InlineData(0, 4u, 1u, SaverState.On)]
    [InlineData(0, 4u, 2u, SaverState.Off)]
    [InlineData(0, 4u, 0u, SaverState.Off)]       // never set since boot
    [InlineData(0, 4u, 7u, SaverState.Unknown)]   // a value this build doesn't know: don't guess
    [InlineData(0, 0u, 0u, SaverState.Unknown)]   // the state exists but holds no data
    [InlineData(0, 8u, 1u, SaverState.Unknown)]   // a different layout on a future build
    [InlineData(unchecked((int)0xC0000034), 4u, 1u, SaverState.Unknown)]   // the state name doesn't exist
    public void Reads_only_the_values_it_knows(int status, uint size, uint value, SaverState expected)
    {
        Assert.Equal(expected, EnergySaverState.Parse(status, size, value));
    }

    [Fact]
    public void Writes_one_for_on_and_two_for_off()
    {
        Assert.Equal(1u, EnergySaverState.ValueFor(on: true));
        Assert.Equal(2u, EnergySaverState.ValueFor(on: false));
    }

    [Theory]
    [InlineData(SaverState.On, SaverState.On, true)]
    [InlineData(SaverState.Off, SaverState.Off, true)]
    [InlineData(SaverState.On, SaverState.Off, false)]      // Windows ignored the write
    [InlineData(SaverState.On, SaverState.Unknown, false)]  // couldn't read it back
    [InlineData(SaverState.Unknown, SaverState.Unknown, false)]
    public void A_switch_counts_only_when_the_read_back_matches(SaverState wanted, SaverState readBack, bool took)
    {
        Assert.Equal(took, EnergySaverState.Took(wanted, readBack));
    }
}

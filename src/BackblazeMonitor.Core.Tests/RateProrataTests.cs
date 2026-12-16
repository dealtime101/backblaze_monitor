using BackblazeMonitor.Core;
using Xunit;

namespace BackblazeMonitor.Core.Tests;

public sealed class RateProrataTests
{
    [Fact]
    public void A_block_longer_than_the_window_counts_for_its_part_inside()
    {
        var now = new DateTime(2026, 12, 15, 12, 0, 0);
        var b = new LogBlock(now, 1e6, 30e6, "slow.bin"); // 30 MB at 1 Mbps: 240 s for a 120 s window
        Assert.Equal(240, b.InFlightSeconds, 0);
        Assert.Equal(1e6, RateCalculator.GetCurrentRate(new[] { b }, now), 0);
    }
}

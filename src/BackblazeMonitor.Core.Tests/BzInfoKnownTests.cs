using BackblazeMonitor.Core;
using Xunit;

namespace BackblazeMonitor.Core.Tests;

public sealed class BzInfoKnownTests
{
    [Fact]
    public void Only_the_mode_makes_the_configuration_known()
    {
        Assert.False(BzInfo.Parse("<bzinfo backup_schedule_type=\"continuously\"></bzinfo>").Known);
        Assert.False(BzInfo.Parse("<bzinfo net_throttle=\"abc\"></bzinfo>").HasLink);
    }

    [Fact]
    public void Manual_values_that_were_not_read_are_not_shown_as_zero() =>
        Assert.Equal("Backblaze manual: ? %, ? threads - click for auto", BzInfo.Parse("<bzinfo net_auto_throttle=\"false\"></bzinfo>").StateText);
}

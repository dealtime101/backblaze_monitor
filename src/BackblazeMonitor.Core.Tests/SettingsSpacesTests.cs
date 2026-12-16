using BackblazeMonitor.Core;
using Xunit;

namespace BackblazeMonitor.Core.Tests;

public sealed class SettingsSpacesTests
{
    [Fact]
    public void Spaces_around_the_equal_sign_are_accepted()
    {
        var s = Settings.Parse("TopMost = True\r\nUnits\t= bytes\r\nPeriod = 1\r\nStallAlertMin = 45\r\nVacationHost = server\r\nVacationKey = C:\\k\r\n");
        Assert.True(s.TopMost);
        Assert.False(s.ShowBits);
        Assert.Equal(1, s.Period);
        Assert.Equal(45, s.StallAlertMin);
        Assert.Equal("server", s.VacationHost);
        Assert.Equal("C:\\k", s.VacationKey);
    }
}

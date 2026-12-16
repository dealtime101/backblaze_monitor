using BackblazeMonitor.Core;
using Xunit;

namespace BackblazeMonitor.Core.Tests;

public sealed class EtaClockChangeTests
{
    // Meaningful on a machine whose zone falls back that night (TZ=America/Toronto), trivial elsewhere
    [Fact]
    public void Finish_time_accounts_for_a_clock_change()
    {
        var start = new DateTime(2026, 11, 1, 4, 30, 0, DateTimeKind.Utc);
        var expected = start.AddHours(3).ToLocalTime().ToString("HH':'mm", System.Globalization.CultureInfo.InvariantCulture);
        Assert.EndsWith(expected, Formatting.FormatEta(3 * 3600, start.ToLocalTime()));
    }
}

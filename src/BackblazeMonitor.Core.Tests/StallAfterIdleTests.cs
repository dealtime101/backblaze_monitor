using BackblazeMonitor.Core;
using Xunit;

namespace BackblazeMonitor.Core.Tests;

public sealed class StallAfterIdleTests
{
    [Fact]
    public void Silence_counts_from_the_moment_files_start_waiting()
    {
        var t = new AlertTracker { StallMin = 120 };
        var start = new DateTime(2026, 12, 15, 6, 0, 0);
        t.OnServiceStatus("Running", start);
        Assert.Null(t.CheckStall(start, 0, "continuously", start.AddHours(5)));
        Assert.Null(t.CheckStall(start, 3, "continuously", start.AddHours(6))); // just appeared
        Assert.Null(t.CheckStall(start, 3, "continuously", start.AddHours(7)));
        Assert.NotNull(t.CheckStall(start, 3, "continuously", start.AddHours(9))); // really stuck
    }
}

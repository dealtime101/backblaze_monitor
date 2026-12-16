using BackblazeMonitor.Core;
using Xunit;

namespace BackblazeMonitor.Core.Tests;

public sealed class AgentPendingTests
{
    private static readonly DateTime Before = new(2026, 12, 15, 10, 0, 0);

    [Fact]
    public void A_run_is_pending_until_it_finishes_or_its_time_limit_has_passed()
    {
        var min = TimeSpan.FromMinutes(1);
        Assert.True(AgentRun.IsPending(Before, (Before, 0), min)); // not started yet
        Assert.True(AgentRun.IsPending(Before, null, min)); // unreadable
        Assert.False(AgentRun.IsPending(Before, (Before.AddSeconds(90), 0), min)); // finished
        Assert.False(AgentRun.IsPending(Before, null, TimeSpan.FromMinutes(6))); // past the limit
    }
}

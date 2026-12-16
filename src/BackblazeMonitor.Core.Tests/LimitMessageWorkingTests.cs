using BackblazeMonitor.Core;
using Xunit;

namespace BackblazeMonitor.Core.Tests;

public sealed class LimitMessageWorkingTests
{
    [Fact]
    public void Working_is_neutral_and_stays_until_the_result()
    {
        var now = new DateTime(2026, 12, 15, 12, 0, 0);
        var m = new LimitMessageState();
        m.Set(LimitMessages.Failed, false);
        m.SetWorking();
        for (var i = 0; i < 3 * LimitMessageState.MessageTicks; i++) Assert.False(m.Tick(null, now));
        Assert.Equal(LimitMessages.Working, m.Text);
        Assert.Equal(MessageTone.Neutral, m.Tone);
        m.Set(LimitMessages.Applied, true);
        Assert.Equal(MessageTone.Good, m.Tone);
        for (var i = 0; i < LimitMessageState.MessageTicks; i++) m.Tick(null, now);
        Assert.Equal("", m.Text);
    }
}

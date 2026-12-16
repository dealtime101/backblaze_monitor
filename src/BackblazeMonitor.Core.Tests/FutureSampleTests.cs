using BackblazeMonitor.Core;
using Xunit;

namespace BackblazeMonitor.Core.Tests;

public sealed class FutureSampleTests
{
    [Fact]
    public void A_sample_dated_in_the_future_is_dropped_and_does_not_count_in_the_rate()
    {
        const long now = 2_000_000_000;
        var samples = new[] { new VolumeSample(now - 7200, "E", 0), new VolumeSample(now + 86400, "E", 999_000) };
        var after = VolumeSamples.Add(samples, new[] { new VolumeInfo("E", 10_000, 2_800) }, now);
        Assert.Equal(new[] { now - 7200, now }, after.Select(s => s.T));
        Assert.Null(VolumeSamples.GetRate(samples, "E", now));
        Assert.Equal(1.0, VolumeSamples.GetRate(after, "E", now));
    }
}

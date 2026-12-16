using BackblazeMonitor.Core;
using Xunit;

namespace BackblazeMonitor.Core.Tests;

public sealed class HoverLeftEdgeTests
{
    [Fact]
    public void Hover_never_picks_a_block_older_than_the_window()
    {
        var now = new DateTime(2026, 12, 15, 12, 0, 0);
        var t0 = now.AddSeconds(-1800);
        var pts = new[] { new LogBlock(t0.AddSeconds(-5), 2e6, 5e6, "old.bin"), new LogBlock(t0.AddSeconds(20), 2e6, 5e6, "in.bin") };
        var hit = GraphCurve.GetHit(pts, null, 0, 0, 272, now, true);
        Assert.True(hit is null || (hit.X >= 0 && !hit.Text.Contains("old.bin")));
        Assert.Null(GraphCurve.GetHit(new[] { pts[0] }, null, 0, 0, 272, now, true));
    }
}

using BackblazeMonitor.Core;
using Xunit;

namespace BackblazeMonitor.Core.Tests;

public sealed class GiantLineTests
{
    [Fact]
    public void A_line_over_the_cap_is_skipped_to_its_end()
    {
        var text = new string('x', 50) + "\nshort\n";
        using var s = new MemoryStream(System.Text.Encoding.ASCII.GetBytes(text));
        var first = LogReader.ReadFrom(s, 0, 16)!;
        Assert.Equal(51, first.Pos);
        var next = LogReader.ReadFrom(s, first.Pos, 16)!;
        Assert.False(next.Restarted);
        Assert.Equal("short\n", next.Text);
    }

    [Fact]
    public void A_line_over_the_cap_and_not_ended_keeps_the_position()
    {
        using var s = new MemoryStream(System.Text.Encoding.ASCII.GetBytes(new string('x', 50)));
        var c = LogReader.ReadFrom(s, 0, 16)!;
        Assert.Equal(0, c.Pos);
        Assert.False(c.More);
    }
}

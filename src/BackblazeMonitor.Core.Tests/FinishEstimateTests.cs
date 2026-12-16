using Xunit;

namespace BackblazeMonitor.Core.Tests;

public class FinishEstimateTests
{
    private static readonly DateTime Noon = new(2026, 12, 16, 12, 0, 0);
    private static readonly Schedule Day = Schedule.Parse("08:00-22:00=8")!; // 1,000,000 bytes/s for 14 h, then free for 10 h
    private const double H = 3600;
    private const double MB = 1_000_000;

    private static double Hours(double bytes, Schedule s, double usual, double live = 0, DateTime? now = null) =>
        FinishEstimate.GetSeconds(bytes, s, usual, live, now ?? Noon) / H;

    [Fact]
    public void Each_stretch_takes_its_share_at_its_own_rate()
    {
        Assert.Equal(5, Hours(5 * H * MB, Day, 4 * MB), 6); // done before 22:00, at the limit
        Assert.Equal(10 + 1, Hours(14 * H * MB, Day, 4 * MB), 6); // 10 h limited, then 4 times faster
        Assert.Equal(24, Hours((10 + 40 + 4) * H * MB, Day, 4 * MB), 6); // a full turn of the clock
        Assert.Equal(240, Hours(540 * H * MB, Day, 4 * MB), 6); // ten of them
    }

    [Fact]
    public void A_limit_above_the_usual_rate_changes_nothing() => Assert.Equal(100, Hours(50 * H * MB, Day, MB / 2), 6);

    [Fact]
    public void A_window_past_midnight()
    {
        var night = Schedule.Parse("22:00-06:00=8")!;
        Assert.Equal(10 + 8 + 1, Hours((40 + 8 + 4) * H * MB, night, 4 * MB), 6);
        Assert.Equal(5 + 1, Hours((5 + 4) * H * MB, night, 4 * MB, 0, Noon.AddHours(-11)), 6); // from 01:00
    }

    [Fact]
    public void The_live_rate_counts_until_the_next_switch_once_it_is_all_from_this_side()
    {
        Assert.Equal(10 + 1, Hours(5 * H * MB + 4 * H * MB, Day, 4 * MB, MB / 2), 6);
        // 20 minutes after the switch, half of it was measured under the limit: the usual rate instead
        Assert.Equal(1, Hours(4 * H * MB, Day, 4 * MB, MB, new DateTime(2026, 12, 16, 22, 20, 0)), 6);
        Assert.Equal(4, Hours(4 * H * MB, Day, 4 * MB, MB, new DateTime(2026, 12, 16, 22, 30, 0)), 6);
    }

    [Fact]
    public void A_break_of_the_limit_goes_at_full_speed_until_its_end()
    {
        double Break(double bytes, Schedule? s, double back, double live = 0, double hours = 2) =>
            FinishEstimate.GetBreakSeconds(bytes, s, back, 4 * MB, live, Noon.AddHours(hours), Noon) / H;

        Assert.Equal(1, Break(4 * H * MB, Day, 0), 6); // done before the end
        Assert.Equal(2 + 8 + 1, Break((8 + 8 + 4) * H * MB, Day, 0), 6); // 2 h free, 8 h in the window, 1 h after 22:00
        Assert.Equal(2 + 3, Break((8 + 3) * H * MB, null, 8 * MB), 6); // back to 8 Mbps
        Assert.Equal(1, Break(10 * H * MB, null, 8 * MB, 10 * MB), 6); // faster than ever measured under the limit
        Assert.Equal(3, Break(12 * H * MB, null, 0), 6); // limit not known
        Assert.Equal(3, Break(3 * H * MB, null, 8 * MB, 0, -0.01), 6); // just over
    }

    [Fact]
    public void Never_endless() =>
        Assert.Equal("done > 100 yr", Formatting.FormatEta(FinishEstimate.GetSeconds(1e15, Day, 1, 0, Noon), Noon));

    [Fact]
    public void The_usual_rate_leaves_out_the_window_idle_time_and_the_current_slot()
    {
        var s = new Dictionary<long, double>();
        void Add(DateTime t, double rate) => s[t.Ticks] = rate * 900;
        for (var i = 0; i < 4; i++) Add(new DateTime(2026, 12, 15, 23, i * 15, 0), 4 * MB);
        Add(new DateTime(2026, 12, 15, 10, 0, 0), MB); // inside the window
        Add(new DateTime(2026, 12, 8, 23, 0, 0), 99 * MB); // over 7 days old
        Add(Noon, 99 * MB);
        Assert.Equal(4 * MB, FinishEstimate.GetUsualRate(new[] { s }, Day, Noon));
        Assert.Equal(3.4 * MB, FinishEstimate.GetUsualRate(new[] { s }, null, Noon)!.Value, 3);

        s.Remove(new DateTime(2026, 12, 15, 23, 0, 0).Ticks);
        Assert.Null(FinishEstimate.GetUsualRate(new[] { s }, Day, Noon)); // under an hour

        // 22:05: the quarter hour that starts at 22:00 is half limited
        var late = Schedule.Parse("08:00-22:05=8")!;
        Add(new DateTime(2026, 12, 15, 22, 0, 0), 2 * MB);
        Assert.Null(FinishEstimate.GetUsualRate(new[] { s }, late, Noon));
    }

    [Fact]
    public void The_remaining_line_and_the_preview()
    {
        var bytes = (long)(14 * H * MB);
        Assert.EndsWith("files - done 23:00", Formatting.GetRemainingText(bytes, 2, MB, Noon, FinishEstimate.GetSeconds(bytes, Day, 4 * MB, MB, Noon)));
        Assert.EndsWith("2 files", Formatting.GetRemainingText(bytes, 2, 0, Noon, 5)); // nothing is being sent: no finish time
        Assert.Equal("With this window: done 23:00  -  with no limit: done 15:30", FinishEstimate.GetPreview("8:00-22:00=8", bytes, 4 * MB, Noon));
        Assert.Equal("", FinishEstimate.GetPreview("8:00-", bytes, 4 * MB, Noon));
        Assert.Equal("", FinishEstimate.GetPreview("8:00-22:00=8", null, 4 * MB, Noon));
        Assert.Equal("", FinishEstimate.GetPreview("8:00-22:00=8", bytes, null, Noon));
    }
}

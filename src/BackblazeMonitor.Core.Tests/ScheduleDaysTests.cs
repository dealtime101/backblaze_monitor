using Xunit;

namespace BackblazeMonitor.Core.Tests;

public class ScheduleDaysTests
{
    private static readonly Schedule Work = Schedule.Parse("08:00-22:00=8 Mon,Tue,Wed,Thu,Fri")!;
    private static readonly Schedule FridayNight = Schedule.Parse("22:00-06:00=8 Fri")!;

    private static DateTime At(int day, int h, int m = 0) => new(2026, 12, day, h, m, 0); // Friday 18, Sunday 20, Monday 21

    [Theory]
    [InlineData("8:00-22:00=3 fri, MON mon", "08:00-22:00=3 Mon,Fri", 34)]
    [InlineData("08:00-22:00=3 Sun", "08:00-22:00=3 Sun", 1)]
    [InlineData("08:00-22:00=3", "08:00-22:00=3", 127)]
    [InlineData("08:00-22:00=3 Mon,Tue,Wed,Thu,Fri,Sat,Sun", "08:00-22:00=3", 127)]
    public void Days_are_read_and_normalised(string spec, string text, int days)
    {
        var s = Schedule.Parse(spec)!;
        Assert.Equal((text, days, "08:00-22:00=3"), (s.Text, s.Days, s.Hours));
        Assert.Equal(s, Schedule.Parse(s.Text));
        Assert.Equal(s.Text, Schedule.WithDays(s.Hours, s.Days));
        Assert.Equal(s, Settings.Parse(new Settings { Schedule = s }.ToFileText()).Schedule);
    }

    [Theory]
    [InlineData("08:00-22:00=3 Lun")]
    [InlineData("08:00-22:00=3Mon")]
    [InlineData("08:00-22:00=3 MonTue")]
    public void Unknown_days_are_rejected(string spec) => Assert.Null(Schedule.Parse(spec));

    [Fact]
    public void No_day_ticked_is_not_a_window()
    {
        Assert.Null(Schedule.Parse(Schedule.WithDays("08:00-22:00=3", 0)));
        Assert.Equal("", Schedule.WithDays("", 2));
    }

    [Fact]
    public void Past_midnight_the_day_is_the_one_the_window_started_on()
    {
        Assert.False(FridayNight.Contains(At(18, 5)));
        Assert.False(FridayNight.Contains(At(18, 21, 59)));
        Assert.True(FridayNight.Contains(At(18, 22)));
        Assert.True(FridayNight.Contains(At(19, 5, 59)));
        Assert.False(FridayNight.Contains(At(19, 6)));
        Assert.False(FridayNight.Contains(At(19, 23)));
        Assert.True(Work.Contains(At(18, 12)));
        Assert.False(Work.Contains(At(19, 12)));
    }

    [Fact]
    public void Next_switch_skips_the_other_days()
    {
        Assert.Equal("22:00 -> none", Work.GetNext(At(18, 12)));
        Assert.Equal("Mon -> 8 Mbps", Work.GetNext(At(18, 22)));
        Assert.Equal("08:00 -> 8 Mbps", Work.GetNext(At(20, 8)));
        Assert.Equal("06:00 -> none", FridayNight.GetNext(At(19, 1)));
        Assert.Equal(At(25, 22), FridayNight.NextSwitch(At(19, 6)));
        Assert.Equal(At(12, 6), FridayNight.LastSwitch(At(18, 21)));
    }

    [Fact]
    public void Applied_means_no_limit_on_the_other_days()
    {
        Assert.True(Work.IsApplied(At(19, 12), 0));
        Assert.False(Work.IsApplied(At(19, 12), 8_000_000));
        Assert.False(Work.IsApplied(At(19, 8), 8_000_000)); // no switch on a Saturday
        Assert.True(Work.IsApplied(At(21, 7, 56), 8_000_000));
        Assert.False(Work.IsApplied(At(21, 12), 0));
    }

    [Fact]
    public void Finish_time_counts_the_free_days()
    {
        const double h = 3600, mb = 1_000_000;
        double Hours(double bytes) => FinishEstimate.GetSeconds(bytes, Work, 4 * mb, 0, At(18, 12)) / h;
        Assert.Equal(10 + 48, Hours((10 + 4 * 48) * h * mb), 6); // Friday limited until 22:00, then free to Monday 08:00
        Assert.Equal(10 + 58 + 2, Hours((10 + 4 * 58 + 2) * h * mb), 6);
        const double week = 70 + 4 * 98; // 70 h limited, 98 h free
        Assert.Equal(168 * 20 + 58, Hours((20 * week + 10 + 4 * 48) * h * mb), 4);
    }

    [Fact]
    public void Usual_rate_takes_the_hours_of_the_free_days()
    {
        var s = new Dictionary<long, double>();
        for (var i = 0; i < 4; i++)
        {
            s[At(19, 12, i * 15).Ticks] = 900 * 4.0; // Saturday noon
            s[At(18, 12, i * 15).Ticks] = 900; // Friday noon: limited
        }

        Assert.Equal(4, FinishEstimate.GetUsualRate(new[] { s }, Work, At(21, 7)));
    }

    [Fact]
    public void The_task_gets_the_days() =>
        Assert.Contains("@{ Start = 1320; End = 360; Days = 5 } $d) {", ScheduleCommands.GetCommand(FridayNight));
}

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
        Assert.Equal((text, days, "08:00-22:00=3"), (s.Text, s.Windows[0].Days, s.Windows[0].Hours));
        Assert.Equal(s, Schedule.Parse(s.Text));
        Assert.Equal(s.Text, LimitWindow.WithDays(s.Windows[0].Hours, s.Windows[0].Days));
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
        Assert.Null(Schedule.Parse(LimitWindow.WithDays("08:00-22:00=3", 0)));
        Assert.Equal("", LimitWindow.WithDays("", 2));
    }

    [Fact]
    public void Past_midnight_the_day_is_the_one_the_window_started_on()
    {
        Assert.False(FridayNight.Windows[0].Contains(At(18, 5)));
        Assert.False(FridayNight.Windows[0].Contains(At(18, 21, 59)));
        Assert.True(FridayNight.Windows[0].Contains(At(18, 22)));
        Assert.True(FridayNight.Windows[0].Contains(At(19, 5, 59)));
        Assert.False(FridayNight.Windows[0].Contains(At(19, 6)));
        Assert.False(FridayNight.Windows[0].Contains(At(19, 23)));
        Assert.True(Work.Windows[0].Contains(At(18, 12)));
        Assert.False(Work.Windows[0].Contains(At(19, 12)));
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
        Assert.Contains("@{ Start = 1320; End = 360; Days = 5; Bits = 8000000 })) {", ScheduleCommands.GetCommand(FridayNight));

    // ---------- Several windows ----------
    private static readonly Schedule Mixed = Schedule.Parse("08:00-22:00=3 Mon,Tue,Wed,Thu,Fri ;; 0:00-24:00=10 Sat,Sun;")!;

    [Fact]
    public void Several_windows_each_with_its_days()
    {
        Assert.Equal("08:00-22:00=3 Mon,Tue,Wed,Thu,Fri; 00:00-24:00=10 Sat,Sun", Mixed.Text);
        Assert.Equal(Mixed, Settings.Parse(new Settings { Schedule = Mixed }.ToFileText()).Schedule);
        Assert.Equal(3_000_000, Mixed.BitsAt(At(18, 12)));
        Assert.Equal(0, Mixed.BitsAt(At(18, 23)));
        Assert.Equal(10_000_000, Mixed.BitsAt(At(19, 0)));
        Assert.Equal(10_000_000, Mixed.BitsAt(At(20, 23, 59)));
        Assert.Equal(0, Mixed.BitsAt(At(21, 0)));
        Assert.Equal("22:00 -> none", Mixed.GetNext(At(18, 12)));
        Assert.Equal("00:00 -> 10 Mbps", Mixed.GetNext(At(18, 22)));
        Assert.Equal(At(21, 0), Mixed.NextSwitch(At(19, 0))); // nothing changes at midnight on Saturday
        Assert.True(Mixed.IsApplied(At(19, 12), 10_000_000));
        Assert.False(Mixed.IsApplied(At(19, 12), 3_000_000));
    }

    [Fact]
    public void The_lower_limit_holds_where_windows_overlap()
    {
        var s = Schedule.Parse("08:00-22:00=10; 12:00-14:00=3; 22:00-23:00=10")!;
        Assert.Equal("12:00 -> 3 Mbps", s.GetNext(At(18, 9)));
        Assert.Equal("14:00 -> 10 Mbps", s.GetNext(At(18, 13)));
        Assert.Equal("23:00 -> none", s.GetNext(At(18, 15))); // two windows end to end at the same limit
    }

    [Fact]
    public void A_limit_that_never_changes()
    {
        var s = Schedule.Parse("00:00-24:00=8")!;
        Assert.Null(s.NextSwitch(At(18, 12)));
        Assert.Equal("8 Mbps", s.GetNext(At(18, 12)));
        Assert.True(s.IsApplied(At(18, 0), 8_000_000));
        Assert.False(s.IsApplied(At(18, 0), 0));
        Assert.Equal(3600, FinishEstimate.GetSeconds(3600e6, s, 4e6, 0, At(18, 12)), 6);
        Assert.Equal(7200, FinishEstimate.GetSeconds(3600e6, s, 4e6, 0.5e6, At(18, 12)), 6);
    }

    [Theory]
    [InlineData("08:00-22:00=3; x")]
    [InlineData(" ; ")]
    [InlineData("08:00-24:01=3")]
    [InlineData("24:00-08:00=3")]
    public void One_wrong_window_rejects_all(string spec) => Assert.Null(Schedule.Parse(spec));

    [Fact]
    public void Finish_time_through_two_limits()
    {
        // From Friday 22:00, 4 MB/s usual: 2 h free, 48 h at 1.25 MB/s, then 1 h free
        const double bytes = (2 * 4 + 48 * 1.25 + 4) * 3600e6;
        Assert.Equal(51 * 3600, FinishEstimate.GetSeconds(bytes, Mixed, 4e6, 0, At(18, 22)), 3);
    }

    [Fact]
    public void The_task_gets_every_window_and_fits_in_a_command_line()
    {
        Assert.Contains(
            "foreach ($s in @(@{ Start = 480; End = 1320; Days = 1, 2, 3, 4, 5; Bits = 3000000 }, @{ Start = 0; End = 1440; Days = 0, 6; Bits = 10000000 })) {",
            ScheduleCommands.GetCommand(Mixed));
        Assert.StartsWith("try {\r\n$t = '2026-12-18T08:00:00', '2026-12-18T22:00:00', '2026-12-18T00:00:00' | ", ScheduleCommands.GetSetup(Mixed, At(18, 12)));
        string Many(int n) => string.Join(";", Enumerable.Range(0, n).Select(i => $"1{i}:11-2{i % 4}:5{i}=99 Mon,Tue,Wed,Thu,Fri,Sat"));
        Assert.Null(Schedule.Parse(Many(Schedule.MaxWindows + 1)));
        var setup = ScheduleCommands.GetSetup(Schedule.Parse(Many(Schedule.MaxWindows))!, At(18, 12), sid: "S-1-5-21-1234567890-1234567890-1234567890-1001");
        Assert.InRange(EncodedCommand.Encode(setup).Length, 1, 32000);
    }
}

using Xunit;

namespace BackblazeMonitor.Core.Tests;

public class DailyTotalsTests
{
    private const double G = 1024.0 * 1024 * 1024;
    private static readonly DateTime Now = new(2026, 12, 16, 12, 0, 0);

    private static Dictionary<long, double>[] Slots(params (DateTime At, double Bytes)[] s) =>
        new[] { s.ToDictionary(x => HistoryCalculator.SlotStart(x.At), x => x.Bytes) };

    private static void InFolder(Action<string> test)
    {
        var dir = Directory.CreateTempSubdirectory("bbm-daily").FullName;
        try
        {
            test(dir);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Slots_add_up_per_day_and_a_day_never_shrinks()
    {
        var d = new DailyTotals(null);
        d.Note(Slots((Now.AddHours(-13), 5), (Now.AddHours(-11), 7), (Now, 8), (Now.AddHours(1), 99)), Now);
        Assert.Equal(new[] { 5.0, 15.0 }, d.Days.Values); // yesterday 23:00, today; never the future
        d.Note(Slots((Now, 8)), Now); // a log left the slots, or is being read again from the start
        Assert.Equal(new[] { 5.0, 15.0 }, d.Days.Values);
    }

    [Fact]
    public void The_file_carries_a_year_and_damaged_lines_are_skipped() => InFolder(dir =>
    {
        var path = Path.Combine(dir, "daily.txt");
        File.WriteAllText(path, "2025-11-01 1\r\n2026-01-05 100\r\nx\r\n2026-13-01 5\r\n2026-12-16 -5\r\n2026-12-16 40\r\n");
        var d = new DailyTotals(path);
        d.Note(Slots((Now, 30)), Now);
        Assert.Equal(new[] { 100.0, 40.0 }, d.Days.Values); // 411 days old: gone; today: the larger of the two
        d.Note(Slots((Now, 50)), Now);
        d.Save();
        Assert.Equal("2026-01-05 100\r\n2026-12-16 50\r\n", File.ReadAllText(path));
    });

    [Fact]
    public void An_unreadable_file_is_not_written_over_and_is_merged_later() => InFolder(dir =>
    {
        var path = Path.Combine(dir, "daily.txt");
        File.WriteAllText(path, "2026-01-05 100\r\n");
        var d = new DailyTotals(path);
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            d.Note(Slots((Now, 30)), Now);
            d.Save();
        }

        Assert.Equal("2026-01-05 100\r\n", File.ReadAllText(path));
        d.Save();
        Assert.Equal("2026-01-05 100\r\n2026-12-16 30\r\n", File.ReadAllText(path));
    });

    [Fact]
    public void Thirty_days_view()
    {
        var d = new DailyTotals(null);
        d.Note(Slots((Now.AddDays(-30), 500 * G), (Now.AddDays(-29), G), (Now, 2 * G)), Now);
        var h = d.Get(false, Now);
        Assert.Equal(30, h.SlotBytes.Length);
        Assert.Equal((G, 2 * G, 3 * G), (h.SlotBytes[0], h.SlotBytes[29], h.Bytes)); // the 31st day back is out
        Assert.Equal(29.5 * 86400, h.Seconds);
        Assert.Equal(2 * G * 8 / 43200, h.Rates[29], 3); // today: over the 12 hours gone by
        Assert.StartsWith("3.00 GB over 30 d  -  average", NetworkTexts.GetStatsText(NetState.Idle, 3, h, 0, 0, true));
        Assert.StartsWith("3.00 GB over 30 d", NetworkTexts.GetStatsText(NetState.NoLog, 3, h, 0, 0, true));
        Assert.StartsWith("Wed, Dec 16  -  2.00 GB  -  average", GraphCurve.GetHit(Array.Empty<LogBlock>(), h, 3, 299, 300, Now, true)!.Text);

        // Drawn by volume: today is twice as high as the first day, whatever the time of day
        var c = GraphCurve.GetHistory(h, 300, 105);
        Assert.Equal(2.0, (103 - c[^1].Y) / (103 - c[0].Y), 3);
    }

    [Fact]
    public void Twelve_months_view()
    {
        var d = new DailyTotals(null);
        d.Note(Slots((new DateTime(2025, 12, 31), 9 * G), (new DateTime(2026, 1, 1), G), (new DateTime(2026, 1, 31), G), (Now, 4 * G)), Now);
        var h = d.Get(true, Now);
        Assert.Equal((12, 2 * G, 4 * G, 6 * G), (h.SlotBytes.Length, h.SlotBytes[0], h.SlotBytes[11], h.Bytes));
        Assert.StartsWith("January 2026  -  2.00 GB", GraphCurve.GetHit(Array.Empty<LogBlock>(), h, 4, 0, 300, Now, true)!.Text);
        Assert.StartsWith("6.00 GB over 12 months", NetworkTexts.GetStatsText(NetState.Idle, 4, h, 0, 0, true));
    }

    [Fact]
    public void The_average_starts_at_the_first_day_on_record_and_nothing_is_nothing()
    {
        var d = new DailyTotals(null);
        Assert.Equal(0, d.Get(false, Now).Bytes);
        Assert.Equal("Nothing sent in the last 12 months", NetworkTexts.GetChartEmptyText(NetState.Idle, 4, 0, d.Get(true, Now)));
        d.Note(Slots((Now.AddDays(-1), G)), Now);
        Assert.Equal(1.5 * 86400, d.Get(false, Now).Seconds);
        Assert.Equal(1.5 * 86400, d.Get(true, Now).Seconds);
    }

    [Fact]
    public void The_monitor_keeps_a_day_after_its_log_left_the_7_days() => InFolder(dir =>
    {
        var daily = Path.Combine(dir, "daily.txt");
        var log = Path.Combine(dir, "01.log");
        var hist = Path.Combine(dir, "historique.txt");
        File.WriteAllText(hist, "01.log " + HistoryCalculator.SlotStart(Now).ToString() + " 1000\r\n");
        var m = new LogMonitor(dir, hist, daily);
        m.LoadHistory();

        // First pass 20 days later: the slot goes, its day stays
        var later = Now.AddDays(20);
        var today = new LogFileInfo(Path.Combine(dir, "05.log"), later, later.ToUniversalTime(), 10);
        m.Sample(new[] { today }, later, (_, _) => new LogChunk("", 10));
        Assert.DoesNotContain(log, m.Logs.Keys);
        Assert.Equal("2026-12-16 1000\r\n", File.ReadAllText(daily));
        Assert.Equal(1000, m.GetHistory(3, later)!.Bytes);
        Assert.Equal(1000, m.GetHistory(4, later)!.Bytes);
        Assert.Equal(0, m.GetHistory(2, later)!.Bytes);
    });
}

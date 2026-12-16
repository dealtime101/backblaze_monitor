using System.Text;
using Xunit;

namespace BackblazeMonitor.Core.Tests;

public class PastDaysTests
{
    private static readonly DateTime Now = new(2026, 12, 16, 12, 0, 0);
    private static readonly DateTime Today = Now.Date;
    private static readonly TimeZoneInfo Minus5 = TimeZoneInfo.CreateCustomTimeZone("t", TimeSpan.FromHours(-5), "t", "t");

    // Shape of the real file: 14 fields
    private static string Line(string op, string utc, string size, string path = "C:\\a\\\u00e9t\u00e9 1.txt") =>
        $"5\t{op}\t---\t{utc}\t4_h63_f0\tu--\t00563837\tk5_n00007\t4547\t000001a2\t000001a2\tcf00\t{size}\t{path}\n";

    private static Dictionary<DateTime, double> Sum(string text, int buffer = 1 << 20)
    {
        var days = new Dictionary<DateTime, double>();
        DoneFiles.Sum(new MemoryStream(Encoding.UTF8.GetBytes(text)), days, Today.AddDays(-2), Minus5, buffer);
        return days;
    }

    [Fact]
    public void Uploads_add_up_per_local_day_the_rest_does_not_count()
    {
        var text = Line("+", "20261216045959", "100") // 23:59 local, the day before
            + Line("+", "20261216050000", "10") + Line("+", "20261216050001", "5")
            + Line("=", "20261216120000", "1000") + Line("!", "20261216120000", "1000") + Line("-", "20261216120000", "0")
            + Line("+", "20261213120000", "7000") // before the days asked for
            + Line("+", "20261399120000", "1") + Line("+", "2026121612", "1") + Line("+", "20261216120000", "12x") + "\n5\t+\n"
            + Line("+", "20261216130000", "1").TrimEnd('\n'); // still being written
        var want = new Dictionary<DateTime, double> { [Today.AddDays(-1)] = 100, [Today] = 15 };
        Assert.Equal(want, Sum(text));
        Assert.Equal(want, Sum(text, 150)); // lines cut by the reads
    }

    [Fact]
    public void A_line_longer_than_the_buffer_is_skipped_and_the_next_ones_count() =>
        Assert.Equal(3, Sum(Line("+", "20261216120000", "1", new string('x', 1000)) + Line("+", "20261216120000", "1") + Line("+", "20261216120000", "2"), 200)[Today]);

    [Fact]
    public void The_folder_old_files_left_out()
    {
        var dir = Directory.CreateTempSubdirectory("bbm-done").FullName;
        try
        {
            Assert.Empty(DoneFiles.Read(Path.Combine(dir, "absent"), Today, Minus5));
            void Write(string name, DateTime at)
            {
                File.WriteAllText(Path.Combine(dir, name), Line("+", "20261216120000", "1"));
                File.SetLastWriteTime(Path.Combine(dir, name), at);
            }

            Write("bz_done_20261213_0.dat", Now);
            Write("bz_done_20261212_0.dat", Now);
            Write("bz_done_20261101_0.dat", Today.AddDays(-20));
            Write("bz_todo_20261216_0.dat", Now);
            Assert.Equal(2, DoneFiles.Read(dir, Today.AddDays(-3), Minus5)[Today]);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    private static void TickUntilRead(PastDays p, DateTime now, Func<bool> done)
    {
        p.Tick(now);
        Assert.True(SpinWait.SpinUntil(() =>
        {
            p.Tick(now);
            return done();
        }, 5000));
    }

    [Fact]
    public void A_year_the_first_time_then_once_a_day_what_came_since()
    {
        var dir = Directory.CreateTempSubdirectory("bbm-past").FullName;
        try
        {
            var path = Path.Combine(dir, "daily.txt");
            var asked = new List<DateTime>();
            Dictionary<DateTime, double> Reader(DateTime from)
            {
                asked.Add(from);
                return new() { [Today.AddDays(-500)] = 1, [Today.AddDays(-100)] = 70, [Today.AddDays(-1)] = 40 };
            }

            var slot = new Dictionary<long, double> { [HistoryCalculator.SlotStart(Now.AddDays(-1))] = 50 };
            var daily = new DailyTotals(path);
            var past = new PastDays(daily, Reader);
            past.Tick(Now);
            Assert.Empty(asked); // daily.txt not read yet
            daily.Note(new[] { slot }, Now);
            TickUntilRead(past, Now, () => daily.CompleteTo is not null);
            Assert.Equal(new[] { 70.0, 50.0 }, daily.Days.Values); // the larger of the two sources; too old: left out
            Assert.Equal("complete 2026-12-16\r\n2026-09-07 70\r\n2026-12-15 50\r\n", File.ReadAllText(path));
            past.Tick(Now);
            past.Tick(Now.AddHours(11));
            Assert.Equal(Today.AddDays(-400), Assert.Single(asked));

            // Next launch, 10 days later
            daily = new DailyTotals(path);
            past = new PastDays(daily, Reader);
            daily.Note(Array.Empty<Dictionary<long, double>>(), Now.AddDays(10));
            TickUntilRead(past, Now.AddDays(10), () => daily.CompleteTo == Today.AddDays(10));
            Assert.Equal(Today.AddDays(-1), asked[1]);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void A_failed_reading_is_reported_and_tried_again_in_an_hour()
    {
        var calls = 0;
        var daily = new DailyTotals(null);
        daily.Note(Array.Empty<Dictionary<long, double>>(), Now);
        var past = new PastDays(daily, _ => ++calls == 1 ? throw new IOException("locked") : new());
        past.Tick(Now);
        Exception? seen = null;
        Assert.True(SpinWait.SpinUntil(() => (seen = Record.Exception(() => past.Tick(Now))) is not null, 5000));
        Assert.IsType<IOException>(seen);
        Assert.Null(daily.CompleteTo);
        past.Tick(Now.AddMinutes(59));
        Assert.Equal(1, calls);
        TickUntilRead(past, Now.AddHours(1), () => daily.CompleteTo is not null);
        Assert.Equal(2, calls);
    }
}

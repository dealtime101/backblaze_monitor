using Xunit;

namespace BackblazeMonitor.Core.Tests;

public class EventJournalTests
{
    private static readonly DateTime Now = new(2026, 12, 16, 12, 0, 0);

    private static string[] Texts(EventJournal j) => j.Events.Select(e => $"{e.Kind} {e.Text}").ToArray();

    [Fact]
    public void Service_changes_with_their_reason()
    {
        var j = new EventJournal(null);
        void On(string s, int min, PauseWitness? w = null, bool asked = false)
        {
            j.OnService(s, Now.AddMinutes(min), w, asked);
            j.OnPass(Now.AddMinutes(min));
        }

        On("Running", 0);
        Assert.Empty(j.Events); // nothing known before: no news
        On("StopPending", 1);
        On("Stopped", 2);
        On("Stopped", 3);
        On("Running", 4);
        On("Stopped", 5, new PauseWitness(Now, "Plex is playing"));
        On("Running", 6);
        On("Stopped", 7, asked: true);
        On("", 8);
        Assert.Equal(
            new[]
            {
                "Fault Service stopped, not from the tile", "Info Service running", "Pause Paused by arr-watch: Plex is playing",
                "Info Service running", "Pause Service stopped from the tile", "Fault Service not found",
            },
            Texts(j));
    }

    [Fact]
    public void Limit_changes_and_those_of_the_time_windows()
    {
        var j = new EventJournal(null);
        var day = Schedule.Parse("08:00-22:00=3");
        j.OnLimit(0, null, Now);
        Assert.Empty(j.Events);
        j.OnLimit(2_500_000, null, Now);
        j.OnLimit(2_500_000, null, Now.AddMinutes(1));
        j.OnLimit(3_000_000, day, Now.AddMinutes(2));
        j.OnLimit(0, day, Now.AddHours(10));
        j.OnLimit(5_000_000, day, Now.AddHours(11));
        Assert.Equal(new[] { "Info Limit: 2.5 Mbps", "Info Limit: 3 Mbps (time window)", "Info No more limit (time window)", "Info Limit: 5 Mbps" }, Texts(j));
    }

    [Fact]
    public void A_long_time_without_a_pass_is_dated_from_its_start()
    {
        var j = new EventJournal(null);
        j.OnPass(Now);
        j.OnPass(Now.AddMinutes(9));
        Assert.Empty(j.Events);
        j.OnPass(Now.AddMinutes(9 + 490));
        Assert.Equal((Now.AddMinutes(9), "Computer asleep, or monitor held up, until Wed 20:19 (8 h 10)"), (j.Events[0].At, j.Events[0].Text));
    }

    [Fact]
    public void Kept_on_disk_7_days_with_the_last_states()
    {
        var dir = Directory.CreateTempSubdirectory("bbm-events").FullName;
        try
        {
            var path = Path.Combine(dir, "events.txt");
            var j = new EventJournal(path);
            j.OnService("Stopped", Now.AddDays(-20), null, false);
            j.OnService("Running", Now.AddDays(-19), null, false);
            j.OnLimit(3_000_000, null, Now.AddDays(-18));
            j.Add(Now, EventKind.Fault, "a\tb\r\nc");
            Assert.Equal(
                "2026-11-27T12:00:00\tInfo\tService\tRunning\tService running (found so at launch)\r\n" +
                "2026-11-28T12:00:00\tInfo\tLimit\t3000000\tLimit: 3 Mbps\r\n2026-12-16T12:00:00\tFault\tOther\t\ta b; c\r\n",
                File.ReadAllText(path));

            File.AppendAllText(path, "damaged\r\n2026-12-16T12:00:00\t9\tOther\t\tx\r\n");
            j = new EventJournal(path);
            j.Load();
            Assert.Equal(3, j.Events.Count);
            j.OnService("Running", Now, null, false); // as it was: nothing to say
            j.OnLimit(3_000_000, null, Now);
            Assert.Equal(3, j.Events.Count);
            j.OnService("Stopped", Now.AddSeconds(1), null, false);
            Assert.Equal("Fault Service stopped, not from the tile (found so at launch)", Texts(j)[^1]);
            Assert.DoesNotContain(j.Events, e => e.State == "Running");
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void A_flapping_service_does_not_fill_the_file()
    {
        var j = new EventJournal(null);
        j.OnLimit(3_000_000, null, Now);
        for (var i = 0; i < 1000; i++) j.OnService(i % 2 == 0 ? "Stopped" : "Running", Now.AddSeconds(i + 1), null, false);
        Assert.Equal(501, j.Events.Count);
        Assert.Equal(EventSource.Limit, j.Events[0].Source);
    }

    [Fact]
    public void Marks_fall_where_the_curve_has_that_time()
    {
        JournalEvent At(DateTime t) => new(t, EventKind.Info, EventSource.Other, "", "x");
        float[] X(int period, params DateTime[] t)
        {
            var p = Periods.At(period);
            var hist = p.ByMonth is { } m ? new DailyTotals(null).Get(m, Now)
                : p.Sec > 0 ? HistoryCalculator.Get(Array.Empty<Dictionary<long, double>>(), p.Sec, p.Step, Now) : null;
            return EventJournal.GetMarks(t.Select(At), hist, period, 300, Now).Select(m => m.X).ToArray();
        }

        Assert.Equal(new[] { 150f }, X(0, Now.AddMinutes(-15), Now.AddMinutes(-31), Now.AddMinutes(1)));
        Assert.Equal(new[] { 0f }, X(1, Now.AddMinutes(15).AddDays(-1), Now.AddDays(-1))); // 96 quarter hours, the current one last
        Assert.Equal(100f, X(1, Now.AddMinutes(15).AddDays(-1).AddHours(8))[0], 2);
        Assert.Equal(new[] { 295f }, X(3, Now)); // noon of the last of 30 days
        Assert.Empty(X(4, Now));
    }

    [Fact]
    public void Tooltip_and_list()
    {
        var j = new EventJournal(null);
        Assert.Equal("Nothing to show yet.", j.GetText());
        j.Add(Now, EventKind.Fault, "stopped");
        j.Add(Now.AddMinutes(1), EventKind.Info, "back");
        Assert.Equal("  Wed 16, 12:01  back\r\n! Wed 16, 12:00  stopped", j.GetText());

        var marks = j.Events.Select((e, i) => ((float)(100 + i * 50), e)).ToList();
        Assert.Equal("Wed 16, 12:00  stopped", EventJournal.GetHover(marks, 104, 270));
        Assert.Equal("", EventJournal.GetHover(marks, 120, 270));
        Assert.EndsWith("\r\n... and 2 more", EventJournal.GetHover(Enumerable.Repeat(marks[0], 6), 100, 270));
        Assert.Equal("hit\r\nevent\r\nhelp", NetworkTexts.GetChartTip(new GraphHit(1, "hit"), "help", "ordinary", "event"));
        Assert.Equal("event\r\nhelp", NetworkTexts.GetChartTip(null, "help", "ordinary", "event"));
    }
}

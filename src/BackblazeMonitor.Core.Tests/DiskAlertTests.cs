using Xunit;

namespace BackblazeMonitor.Core.Tests;

public class DiskAlertTests
{
    private const long Day = 86400;
    private static readonly VolumeInfo E = new("E", 1000, 100);
    private static readonly VolumeInfo F = new("F", 1000, 100);

    // One sample every 6 h up to day "to"
    private static IEnumerable<VolumeSample> Run(string drive, double from, double to, long step) =>
        Enumerable.Range(0, (int)((to - from) * 4) + 1).Select(i => new VolumeSample((long)(from * Day) + i * 6 * 3600, drive, 900 + i * step));

    private static string Alerts(IEnumerable<VolumeSample> samples, VolumeInfo[] vols, int days = 7, string ignored = "") =>
        string.Join(" | ", VolumeSamples.GetAlerts(samples.ToList(), vols, days, ignored).Select(a => a.Text));

    [Fact]
    public void A_disk_without_progress_while_another_moves_on()
    {
        var s = Run("E", 0, 7, 0).Concat(Run("F", 0, 7, 10)).ToList();
        Assert.Equal("E: no progress while other disks move on for 7 days", Alerts(s, new[] { E, F }));
        Assert.Equal("", Alerts(s.Where(x => x.T < 7 * Day), new[] { E, F })); // not yet
        Assert.Equal("", Alerts(s, new[] { E with { Remaining = 0 }, F })); // nothing left to do
        Assert.Equal("", Alerts(s, new[] { E, F }, 0));
        Assert.Equal("", Alerts(s, new[] { E, F }, 7, "g, e"));
        Assert.Equal("", Alerts(s, new[] { E, F }, 8));
        Assert.Equal("", Alerts(s, Array.Empty<VolumeInfo>())); // unreadable reports say nothing
    }

    [Fact]
    public void Nothing_moving_at_all_is_not_one_disk_at_fault() =>
        Assert.Equal("", Alerts(Run("E", 0, 8, 0).Concat(Run("F", 0, 8, 0)), new[] { E, F }));

    [Fact]
    public void A_shrinking_selection_is_not_progress()
    {
        var s = Run("E", 0, 8, -10).Concat(Run("F", 0, 8, 10));
        Assert.Equal("E: no progress while other disks move on for 8 days", Alerts(s, new[] { E, F }));
    }

    [Fact]
    public void Time_with_the_computer_off_does_not_count()
    {
        // Off from day 1 to day 8; F moves on as soon as it is back
        var s = Run("E", 0, 1, 0).Concat(Run("F", 0, 1, 10)).Concat(Run("E", 8, 8.5, 0)).Concat(Run("F", 8, 8.5, 1000));
        Assert.Equal("", Alerts(s, new[] { E, F }, 2));
        Assert.Equal("E: no progress while other disks move on for 1 day", Alerts(s, new[] { E, F }, 1)); // 1 + 0.5 watched

        // Off every weekend: the days before are not lost
        var weeks = new[] { 0, 7 }.SelectMany(d => Run("E", d, d + 4, 0).Concat(Run("F", d, d + 4, 10)));
        Assert.Equal("E: no progress while other disks move on for 8 days", Alerts(weeks, new[] { E, F }));
    }

    [Fact]
    public void A_disk_plugged_back_in_starts_again()
    {
        var s = Run("E", 0, 1, 0).Concat(Run("E", 20, 21, 0)).Concat(Run("F", 0, 21, 10));
        Assert.Equal("", Alerts(s, new[] { E, F }));
    }

    [Fact]
    public void A_disk_that_left_the_reports()
    {
        var s = Run("E", 0, 1, 0).Concat(Run("F", 0, 8, 10)).ToList();
        Assert.Equal("E: not connected, or not in the Backblaze reports, for 7 days", Alerts(s, new[] { F }));
        Assert.Equal("E: not connected, or not in the Backblaze reports, for 7 days", Alerts(s, new[] { F }, 1));
        Assert.Equal("", Alerts(s.Where(x => x.T < 8 * Day), new[] { F }));
        Assert.Equal("", Alerts(s, new[] { F }, 7, "E"));
        var empty = s.Select(x => x.D == "E" ? x with { C = 0 } : x);
        Assert.Equal("", Alerts(empty, new[] { F })); // nothing of it was ever selected
    }

    [Fact]
    public void A_missing_disk_stays_pointed_out_after_the_30_days_of_samples()
    {
        IReadOnlyList<VolumeSample> s = Array.Empty<VolumeSample>();
        for (var h = 0; h <= 40 * 24; h++) s = VolumeSamples.Add(s, h < 24 ? new[] { E, F } : new[] { F with { Remaining = 1000 - h } }, 1_000_000 + h * 3600);
        Assert.Equal("E: not connected, or not in the Backblaze reports, for 39 days", Alerts(s, new[] { F }));
    }

    [Fact]
    public void A_disk_taken_out_of_the_backup_is_forgotten_an_unplugged_one_is_not()
    {
        var dir = Directory.CreateTempSubdirectory("bbm-forget").FullName;
        try
        {
            var path = Path.Combine(dir, "volumes.txt");
            var store = new VolumeSampleStore(path);
            store.Record(new[] { E, F, new VolumeInfo("G", 10, 0) }, 1_000_000);
            var chosen = BackupReports.ReadChosen("<bzvolume bzVolumeGuid=\"a\" mountPointPath=\"f:\\\" />");
            Assert.Equal("F", Assert.Single(chosen));

            store.ForgetRemoved(BackupReports.ReadChosen(null), _ => true); // unreadable: nothing is known
            Assert.Equal(3, store.Samples.Count);
            store.ForgetRemoved(chosen, d => d != "G");
            Assert.Equal("F G", string.Join(' ', store.Samples.Select(x => x.D)));
            store.RetryPending();
            Assert.Equal(2, VolumeSamples.Read(path).Count);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void One_alert_per_disk_then_one_end()
    {
        var t = new AlertTracker();
        DiskAlert e = new("E", false, 7), f = new("F", true, 7);
        var none = Array.Empty<DiskAlert>();
        Assert.Equal((null, 0), (t.CheckDisks(none).Raised, t.CheckDisks(none).Over.Count));
        Assert.Equal(e.Text, t.CheckDisks(new[] { e }).Raised);
        Assert.Null(t.CheckDisks(new[] { e with { Days = 8 } }).Raised); // same alert, a day later
        Assert.Equal(f.Text, t.CheckDisks(new[] { e, f }).Raised);
        var unplugged = t.CheckDisks(new[] { e with { Missing = true }, f });
        Assert.NotNull(unplugged.Raised); // another problem with the same disk
        Assert.Empty(unplugged.Over);
        Assert.Equal("Disk E: nothing to report any more.", Assert.Single(t.CheckDisks(new[] { f }).Over));
        Assert.Empty(t.CheckDisks(new[] { f }).Over);
    }

    [Fact]
    public void The_window_lists_the_disks_and_how_to_ignore_them()
    {
        var text = VolumeSamples.GetText(new[] { F }, Array.Empty<VolumeSample>(), new DateTime(2026, 12, 16), new[] { new DiskAlert("E", true, 9) });
        Assert.Contains("\r\n\r\nE: not connected, or not in the Backblaze reports, for 9 days\r\nTo ignore a disk: IgnoreDisks=E in settings.txt", text);
    }

    [Fact]
    public void The_keys_typed_by_hand_survive_a_save()
    {
        var dir = Directory.CreateTempSubdirectory("bbm-disk").FullName;
        try
        {
            var path = Path.Combine(dir, "settings.txt");
            var s = Settings.Load(path);
            Assert.Equal((7, ""), (s.DiskAlertDays, s.IgnoreDisks));
            File.WriteAllText(path, "DiskAlertDays=3\r\nIgnoreDisks = E, F\r\n");
            Assert.True(s.Save(path));
            Assert.True(s.Save(path));
            var back = Settings.Load(path);
            Assert.Equal((3, "E, F"), (back.DiskAlertDays, back.IgnoreDisks));
            Assert.Single(File.ReadAllLines(path), l => l.Contains("IgnoreDisks"));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}

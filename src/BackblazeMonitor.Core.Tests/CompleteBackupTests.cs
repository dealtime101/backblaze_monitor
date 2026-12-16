using BackblazeMonitor.Core;
using Xunit;

namespace BackblazeMonitor.Core.Tests;

public sealed class CompleteBackupTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 12, 15, 17, 0, 0, DateTimeKind.Utc);
    private readonly string _dir = Directory.CreateTempSubdirectory("bbm-complete").FullName;

    private string FilePath => Path.Combine(_dir, "complete.txt");

    public void Dispose() => Directory.Delete(_dir, true);

    [Fact]
    public void A_trickle_that_never_ends_rings_once_and_the_wait_survives_a_restart()
    {
        var b = new CompleteBackup(FilePath);
        b.Note(5_000, Now, Now);
        Assert.False(b.Seen);
        Assert.StartsWith("Never complete since Dec 15", b.GetText(Now));

        b = new CompleteBackup(FilePath); // restart: the wait goes on from the same day
        var alerts = new AlertTracker { CompleteDays = 7 };
        b.Note(4_000, Now.AddDays(6), Now.AddDays(6));
        Assert.Null(alerts.CheckComplete(b, Now.AddDays(6)));
        b.Note(3_000, Now.AddDays(7), Now.AddDays(7));
        Assert.Equal("No complete backup in the 7 days since the monitor began watching.", alerts.CheckComplete(b, Now.AddDays(7)));
        Assert.Null(alerts.CheckComplete(b, Now.AddDays(8))); // same wait

        b.Note(0, Now.AddDays(9), Now.AddDays(9)); // complete, then files again
        b.Note(10, Now.AddDays(10), Now.AddDays(10));
        Assert.Null(alerts.CheckComplete(b, Now.AddDays(15)));
        Assert.Equal("The last complete backup was 7 days ago.", alerts.CheckComplete(b, Now.AddDays(16)));
    }

    [Fact]
    public void The_date_is_the_one_of_the_report_not_of_its_reading()
    {
        var b = new CompleteBackup(FilePath);
        var report = Now.AddDays(-18).AddMilliseconds(345); // Backblaze stopped since: the report still says 0
        b.Note(0, report, Now);
        Assert.True(b.Seen);
        Assert.EndsWith(" (18 days ago)", b.GetText(Now));
        Assert.NotNull(new AlertTracker().CheckComplete(b, Now));
        Assert.Null(new AlertTracker { CompleteDays = 0 }.CheckComplete(b, Now));

        var written = File.GetLastWriteTimeUtc(FilePath);
        File.SetLastWriteTimeUtc(FilePath, written.AddHours(-1));
        new CompleteBackup(FilePath).Note(0, report, Now); // same report after a restart: no write
        Assert.Equal(written.AddHours(-1), File.GetLastWriteTimeUtc(FilePath));
    }

    [Fact]
    public void An_unknown_or_older_report_changes_nothing_and_a_date_to_come_is_now()
    {
        var b = new CompleteBackup(FilePath);
        b.Note(null, null, Now);
        Assert.Equal("", b.GetText(Now));
        Assert.Null(new AlertTracker().CheckComplete(b, Now));
        Assert.False(File.Exists(FilePath));
        b.Note(0, Now.AddDays(3), Now);
        Assert.Equal(Now, b.SinceUtc);
        b.Note(0, Now.AddDays(-3), Now);
        Assert.Equal(Now, b.SinceUtc);
        Assert.DoesNotContain("ago", b.GetText(Now.AddHours(23)));
        Assert.EndsWith(" (1 day ago)", b.GetText(Now.AddHours(24)));
    }

    [Fact]
    public void A_damaged_file_starts_a_new_watch_and_a_failed_write_is_tried_again()
    {
        File.WriteAllText(FilePath, "Complete=zz");
        var b = new CompleteBackup(FilePath);
        b.Note(5, Now, Now);
        Assert.False(b.Seen);
        Assert.StartsWith("Watching=", File.ReadAllText(FilePath));

        var late = Path.Combine(_dir, "later", "complete.txt"); // its folder is not there yet
        var c = new CompleteBackup(late);
        Assert.ThrowsAny<IOException>(() => c.Note(0, Now, Now));
        Directory.CreateDirectory(Path.GetDirectoryName(late)!);
        c.Note(0, Now, Now);
        Assert.StartsWith("Complete=", File.ReadAllText(late));
    }
}

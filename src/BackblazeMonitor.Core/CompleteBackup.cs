using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace BackblazeMonitor.Core;

/// <summary>
/// When the backup was last complete: the write time of the last report that said 0 bytes remaining. Kept in
/// complete.txt across launches, since the report only holds the present. Until a complete backup has been seen,
/// the file holds the moment the watch began, so that "never finished" has a start to count from.
/// </summary>
public sealed class CompleteBackup
{
    private static readonly Regex Line = new(@"^(Complete|Watching)=([0-9]{1,11})\s*$", RegexOptions.CultureInvariant);

    private readonly string _path;
    private bool _loaded;
    private bool _unsaved;

    public CompleteBackup(string path) => _path = path;

    /// <summary>Last complete backup, or start of the watch (UTC); <c>null</c> = no report read yet.</summary>
    public DateTime? SinceUtc { get; private set; }

    /// <summary>Whether <see cref="SinceUtc"/> is a complete backup, not just the start of the watch.</summary>
    public bool Seen { get; private set; }

    /// <summary>
    /// Takes the report of this pass into account, and writes the file when that changed something. Throws when the
    /// file cannot be written or cannot be read (nothing is then written over it); the next call tries again.
    /// </summary>
    /// <param name="bytes">Remaining bytes; <c>null</c> = unknown, which says nothing either way.</param>
    /// <param name="stampUtc">Write time of the report.</param>
    public void Note(long? bytes, DateTime? stampUtc, DateTime nowUtc)
    {
        if (!_loaded) Load();
        if (bytes == 0 && stampUtc is { } stamp)
        {
            if (stamp > nowUtc) stamp = nowUtc; // a clock set back since: never a date to come
            if (!Seen || stamp > SinceUtc) Set(true, stamp);
        }
        else if (bytes > 0 && SinceUtc is null)
        {
            Set(false, nowUtc);
        }

        if (!_unsaved) return;
        var seconds = new DateTimeOffset(SinceUtc!.Value).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        AtomicFile.WriteAllText(_path, (Seen ? "Complete=" : "Watching=") + seconds + "\r\n", new UTF8Encoding(false));
        _unsaved = false;
    }

    private void Set(bool seen, DateTime utc)
    {
        // Whole seconds, as the file holds them: the same report read after a restart is not a newer one
        var whole = new DateTime(utc.Ticks - (utc.Ticks % TimeSpan.TicksPerSecond), DateTimeKind.Utc);
        if (Seen == seen && SinceUtc == whole) return;
        Seen = seen;
        SinceUtc = whole;
        _unsaved = true;
    }

    private void Load()
    {
        var m = Line.Match(File.Exists(_path) ? File.ReadAllText(_path) : "");
        _loaded = true;
        if (!m.Success) return;
        Seen = m.Groups[1].Value == "Complete";
        SinceUtc = DateTime.UnixEpoch.AddSeconds(long.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture));
    }

    /// <summary>The line under "Remaining"; empty when nothing is known yet.</summary>
    public string GetText(DateTime nowUtc)
    {
        if (SinceUtc is not { } since) return "";
        var days = Days(since, nowUtc);
        var ago = days == 0 ? "" : days == 1 ? " (1 day ago)" : string.Format(BzConstants.Invariant, " ({0:N0} days ago)", days);
        var when = since.ToLocalTime().ToString(Seen ? "MMM d, HH':'mm" : "MMM d", BzConstants.English);
        return (Seen ? "Last complete: " : "Never complete since ") + when + ago;
    }

    /// <summary>Whole days between two UTC times, never negative.</summary>
    internal static int Days(DateTime fromUtc, DateTime toUtc) => Math.Max(0, (int)(toUtc - fromUtc).TotalDays);
}

using System.Globalization;
using System.Text.RegularExpressions;

namespace BackblazeMonitor.Core;

/// <summary>
/// Starts and stops of the service as Backblaze's own service writes them (bzserv*.log, readable by everyone until it is
/// zipped, two or three days later): they tell what happened while the monitor was closed. Windows does not record them.
/// </summary>
public static partial class ServiceLog
{
    private const int RestartSeconds = 60;

    [GeneratedRegex(@"^(\d{4}-\d\d-\d\d \d\d:\d\d:\d\d)(?:\.\d+)?\s+(\d+) - (.*)$")]
    private static partial Regex LinePattern();

    /// <summary>Reads the logs written since <paramref name="from"/> (UTC), oldest event first.</summary>
    public static List<JournalEvent> Read(string dir, DateTime from)
    {
        if (!Directory.Exists(dir)) return new();
        return new DirectoryInfo(dir).GetFiles("bzserv*.log").Where(f => f.LastWriteTimeUtc >= from)
            .SelectMany(f => Parse(SharedFile.ReadText(f.FullName) ?? "", f.LastWriteTimeUtc, TimeZoneInfo.Local))
            .OrderBy(e => e.At).ToList();
    }

    /// <summary>The events of one log.</summary>
    /// <param name="writtenUtc">
    /// Write time of the file, which is that of its last line. The lines are meant to be in UTC but were measured one hour
    /// behind it in winter: the difference, to the half hour, corrects them. A file where it makes no sense is left out.
    /// </param>
    public static List<JournalEvent> Parse(string text, DateTime writtenUtc, TimeZoneInfo zone)
    {
        var lines = new List<(DateTime At, string Pid, string Text)>();
        foreach (var l in text.Split('\n'))
        {
            var m = LinePattern().Match(l.TrimEnd('\r'));
            if (m.Success && DateTime.TryParseExact(m.Groups[1].Value, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var at))
            {
                lines.Add((at, m.Groups[2].Value, m.Groups[3].Value));
            }
        }

        var events = new List<JournalEvent>();
        if (lines.Count == 0) return events;
        var behind = (writtenUtc - lines[^1].At).TotalMinutes;
        var shift = Math.Round(behind / 30) * 30;
        if (Math.Abs(behind - shift) > 5 || Math.Abs(shift) > 14 * 60) return events;

        DateTime Local(DateTime at) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(at.AddMinutes(shift), DateTimeKind.Utc), zone);
        void Add(DateTime at, EventKind kind, string state, string what) => events.Add(new JournalEvent(Local(at), kind, EventSource.Service, state, what));

        string? running = null; // process of the service, while it runs
        var last = DateTime.MinValue; // its last line
        DateTime? stopped = null; // last line of a stop on request
        foreach (var (at, pid, what) in lines)
        {
            if (what == "starting bzserv as a service")
            {
                if (running is not null) Add(last, EventKind.Fault, "Stopped", "Service ended without being asked to");
                if (stopped is { } s && (at - s).TotalSeconds <= RestartSeconds)
                {
                    events.RemoveAt(events.Count - 1);
                    Add(at, EventKind.Info, "Running", "Service restarted");
                }
                else
                {
                    Add(at, EventKind.Info, "Running", "Service running");
                }

                (running, stopped) = (pid, null);
            }
            else if (what.Contains("asked to stop bzserv", StringComparison.Ordinal))
            {
                var off = what.Contains("SERVICE_CONTROL_SHUTDOWN", StringComparison.Ordinal);
                Add(at, EventKind.Pause, "Stopped", off ? "Computer shut down or restarted" : "Service stopped on request, the monitor was not watching");
                (running, stopped) = (null, off ? null : at);
            }

            if (pid == running) last = at;
        }

        return events;
    }
}

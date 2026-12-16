using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace BackblazeMonitor.Core;

/// <summary>
/// The text a user sends with a request for help: what the tile knows, in plain lines, with nothing personal. No file
/// name from the backup, no path outside Windows and Backblaze, no account, computer, host or address.
/// </summary>
public static class Diagnostic
{
    private const int ErrorLines = 80;

    private static readonly string[] PrivateKeys = { "VacationHost", "VacationKey", "AlertUrl" };

    // Where a path ends, spaces and all. Between quotes, as .NET writes it: at the closing quote, which is followed by a
    // space or punctuation and has no other closing quote after it ("Girls' photo.jpg'" goes on). Without quotes: at a
    // character no path can hold, or at the end of the line; better to lose words than to leave half a name. The
    // Windows and Backblaze folders are named the same everywhere, and say something: they stay.
    private const string Root = @"(?:(?<![A-Za-z])[A-Za-z]:[\\/]|\\\\(?=[^\s\\])|file:/)";

    private static readonly Regex Private = new(
        @"(?<keep>(?<![A-Za-z])[A-Za-z]:\\(?:ProgramData\\Backblaze(?:Monitor)?|Program Files(?: \(x86\))?\\Backblaze|Windows)(?=\\)[^\s'""<>|]*)" +
        @"|(?<path>(?<=')" + Root + @"[^\r\n""]*?(?='(?=[\s.,;:)\]]|$)(?![^'\r\n]*[^\s('\r\n]'(?![A-Za-z]))|[""\r\n]|$))" +
        @"|(?<path>" + Root + @"(?:[^\r\n"":*?<>|]|:(?=[\\/]))*)" +
        @"|(?<mail>[^\s'""<>]+@[^\s'""<>]+)" +
        @"|(?<ip>(?<!Version=|[\d.])\d{1,3}(?:\.\d{1,3}){3}(?![\d.]*\d))",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    /// <summary>Hides what is personal in a text: the known values first, then any path, mail or IP address.</summary>
    /// <param name="known">Values to hide and what to write instead; empty ones are skipped.</param>
    public static string Mask(string text, IEnumerable<(string Value, string Label)> known)
    {
        var labels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (value, label) in known)
        {
            if (value.Trim().Length > 1) labels.TryAdd(value.Trim(), label);
        }

        if (labels.Count > 0)
        {
            // Longest first, whole words only: an account named "dan" must not cut "standard"
            var any = string.Join("|", labels.Keys.OrderByDescending(k => k.Length).Select(Regex.Escape));
            text = Regex.Replace(text, $"(?<![A-Za-z0-9])(?:{any})(?![A-Za-z0-9])", m => labels[m.Value], RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }

        return Private.Replace(text, m =>
            m.Groups["keep"].Success ? m.Value : m.Groups["path"].Success ? "<path>" : m.Groups["mail"].Success ? "<address>" : "<ip>");
    }

    /// <summary>The values of settings.txt to hide wherever they show up: the remote host (whole, account, name), its key, the alert address.</summary>
    public static IEnumerable<(string Value, string Label)> Secrets(Settings s)
    {
        yield return (s.VacationHost, "<host>");
        foreach (var part in s.VacationHost.Split('@')) yield return (part, "<host>");
        yield return (s.VacationKey, "<key>");
        yield return (s.AlertUrl, "<alert address>");
    }

    /// <summary>The lines of settings.txt; of the private ones, only that they are filled in.</summary>
    public static IEnumerable<string> SettingsLines(Settings s) => s.ToLines().Select(l =>
    {
        var key = l.Split('=')[0];
        return PrivateKeys.Contains(key) ? key + "=(set, hidden)" : l;
    });

    /// <summary>The last lines of error.log.</summary>
    public static string Tail(string? log)
    {
        if (string.IsNullOrWhiteSpace(log)) return "(empty)";
        var lines = log.TrimEnd().Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        var cut = lines.Count > ErrorLines ? $"(last {ErrorLines} of {lines.Count} lines)\r\n" : "";
        return cut + string.Join("\r\n", lines.TakeLast(ErrorLines));
    }

    /// <summary>A date and how long ago it was.</summary>
    public static string Age(DateTime? at, DateTime now)
    {
        if (at is not { } t) return "unknown";
        var ago = now - t;
        var text = ago < TimeSpan.Zero ? "in the future"
            : ago.TotalHours < 1 ? $"{(int)ago.TotalMinutes} min ago"
            : ago.TotalDays < 2 ? $"{(int)ago.TotalHours} h ago"
            : $"{(int)ago.TotalDays} d ago";
        return string.Create(CultureInfo.InvariantCulture, $"{t:yyyy-MM-dd HH:mm} ({text})");
    }

    /// <summary>State of a scheduled task, from what the Task Scheduler gives.</summary>
    /// <param name="state">TASK_STATE: 1 disabled, 2 queued, 3 ready, 4 running.</param>
    public static string TaskText(int state, DateTime lastRun, int lastResult, DateTime now)
    {
        var text = state switch { 1 => "disabled", 2 => "queued", 3 => "ready", 4 => "running", _ => "state unknown" };
        // Never run: the scheduler answers a date in 1999 and SCHED_S_TASK_HAS_NOT_RUN
        return lastResult == 0x41303 || lastRun.Year < 2000
            ? text + ", never run"
            : string.Create(CultureInfo.InvariantCulture, $"{text}, last run {Age(lastRun, now)}, result 0x{lastResult:X}");
    }

    /// <summary>Puts the report together and hides what is personal in all of it but the first section (versions, which look like IP addresses).</summary>
    /// <param name="versions">First section.</param>
    /// <param name="sections">The others: title and lines.</param>
    /// <param name="known">See <see cref="Mask"/>.</param>
    public static string Build(IEnumerable<string> versions, IEnumerable<(string Title, IEnumerable<string> Lines)> sections, IEnumerable<(string Value, string Label)> known)
    {
        var rest = new StringBuilder();
        foreach (var (title, lines) in sections)
        {
            rest.Append("\r\n== ").Append(title).Append(" ==\r\n");
            foreach (var line in lines) rest.Append(line).Append("\r\n");
        }

        return string.Concat(versions.Select(v => v + "\r\n")) + Mask(rest.ToString(), known);
    }
}

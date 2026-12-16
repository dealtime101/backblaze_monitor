using System.Globalization;
using System.Text;

namespace BackblazeMonitor.Core;

/// <summary>How an event is shown on the chart.</summary>
public enum EventKind
{
    /// <summary>A change that is neither: running again, limit changed.</summary>
    Info,

    /// <summary>Nothing is sent, and somebody wanted it.</summary>
    Pause,

    /// <summary>Nobody asked for it.</summary>
    Fault,
}

/// <summary>What an event is about.</summary>
public enum EventSource
{
    Service,
    Limit,
    Other,
}

/// <summary>A dated event.</summary>
/// <param name="At">Local time.</param>
/// <param name="State">Service state or limit in bits per second after the event: what the next one is compared with.</param>
public sealed record JournalEvent(DateTime At, EventKind Kind, EventSource Source, string State, string Text);

/// <summary>A mark on the chart.</summary>
/// <param name="X">Column, in chart pixels.</param>
public readonly record struct GraphMark(float X, EventKind Kind);

/// <summary>
/// What happened over the last 7 days, to explain the dips of the chart: stops and pauses of the service, changes of the
/// limit, alerts, times the monitor was not watching. Kept in events.txt, one event per line, fields between tabs. The
/// last state of the service and of the limit stays past 7 days: it is what the next one is compared with.
/// </summary>
public sealed class EventJournal
{
    private const int KeepDays = 7;
    private const int MaxEvents = 500; // a service that flaps must not fill the file
    private const int GapMinutes = 10;
    private const string DateFormat = "yyyy-MM-dd'T'HH:mm:ss";

    private readonly string? _path;
    private List<JournalEvent> _events = new();
    private bool _loaded;
    private bool _dirty;
    private DateTime? _lastPass;

    /// <param name="path">Path of events.txt; <c>null</c> = memory only.</param>
    public EventJournal(string? path) => _path = path;

    /// <summary>The events, oldest first.</summary>
    public IReadOnlyList<JournalEvent> Events => _events;

    /// <summary>Adds an event and saves.</summary>
    public void Add(DateTime at, EventKind kind, string text, EventSource source = EventSource.Other, string state = "")
    {
        if (!_loaded) Load();
        text = string.Join("; ", text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).Replace('\t', ' ').Replace('\r', ' ');
        _events.Add(new JournalEvent(at, kind, source, state, text.Length > 300 ? text[..300] : text));
        _dirty = true;
        Prune(at);
        Save();
    }

    /// <summary>The service state of this pass ("" = no such service). States that only last a moment are left out.</summary>
    /// <param name="witness">The stop was wanted by an external tool.</param>
    public void OnService(string status, DateTime now, PauseWitness? witness)
    {
        var kind = ServiceText.Classify(status);
        if (kind == ServiceStatusKind.Transitional) return;
        if (!_loaded) Load();
        var before = Last(EventSource.Service);
        if (before is null ? kind == ServiceStatusKind.Running : before.State == status) return;
        // The request explains one stop: the next one, even a minute later, is something else
        var asked = kind == ServiceStatusKind.Stopped && _askedAt is { } t && Elapsed.Minutes(t, now) < 5;
        if (kind == ServiceStatusKind.Stopped) _askedAt = null;
        // Seen for the first time since the launch: it may have happened long before
        var since = _seenService ? "" : " (found so at launch)";
        var (shown, text) = kind switch
        {
            ServiceStatusKind.Running => (EventKind.Info, "Service running"),
            ServiceStatusKind.NotFound => (EventKind.Fault, "Service not found"),
            ServiceStatusKind.Paused => (EventKind.Pause, "Service paused"),
            _ when witness is not null => (EventKind.Pause, PausedText(witness)),
            _ when asked => (EventKind.Pause, "Service stopped from the tile"),
            _ => (EventKind.Fault, "Service stopped, not from the tile"),
        };
        Add(now, shown, text + since, EventSource.Service, status);
    }

    private bool _seenService;
    private bool _seenLimit;
    private DateTime? _askedAt;

    /// <summary>A stop was asked from the tile: the next one seen, in the 5 minutes, is that one.</summary>
    public void MarkAsked(DateTime now) => _askedAt = now;

    /// <summary>
    /// Adds the starts and stops found in <see cref="ServiceLog"/>, except those already here: called at the launch,
    /// before the first <see cref="OnService"/>, for the time the monitor was closed.
    /// </summary>
    public void Import(IEnumerable<JournalEvent> found, PauseWitness? witness, DateTime now)
    {
        if (!_loaded) Load();
        foreach (var e in found)
        {
            if (e.At > now || e.At < now.AddDays(-KeepDays)) continue;
            if (_events.Any(k => k.Source == EventSource.Service && k.State == e.State && Math.Abs((k.At - e.At).TotalMinutes) <= 2)) continue;
            var paused = e.State == "Stopped" && witness is not null && e.At >= witness.At.AddSeconds(-5) && e.At <= witness.At.AddMinutes(5);
            _events.Add(paused ? e with { Text = PausedText(witness!) } : e);
            _dirty = true;
        }

        if (!_dirty) return;
        Prune(now);
        Save();
    }

    private static string PausedText(PauseWitness witness) => "Paused by arr-watch" + (witness.Why.Length > 0 ? ": " + witness.Why : "");

    /// <summary>The limit just read.</summary>
    /// <param name="changedAt">When Windows last wrote it; <c>null</c> = unknown.</param>
    /// <param name="schedule">The time windows in place: said when the limit is theirs.</param>
    public void OnLimit(double bits, Schedule? schedule, DateTime now, DateTime? changedAt = null)
    {
        if (!_loaded) Load();
        var first = !_seenLimit;
        _seenLimit = true;
        var state = bits.ToString("F0", CultureInfo.InvariantCulture);
        var before = Last(EventSource.Limit);
        if ((before?.State ?? "0") == state) return;
        var dated = changedAt <= now && (before is null || changedAt > before.At);
        if (dated) now = changedAt!.Value;
        var why = schedule is not null && Math.Abs(schedule.BitsAt(now) - bits) < 8 ? " (time window)" : "";
        Add(now, EventKind.Info, (bits > 0 ? "Limit: " + QosChoices.LabelFor(bits) : "No more limit") + why + (first && !dated ? " (found so at launch)" : ""), EventSource.Limit, state);
    }

    /// <summary>To call on every pass, after <see cref="OnService"/>: a long time without one is an event too.</summary>
    public void OnPass(DateTime now)
    {
        _seenService = true;
        if (_lastPass is { } last && Elapsed.Minutes(last, now) is var min && min >= GapMinutes)
        {
            Add(last, EventKind.Pause, string.Create(
                BzConstants.English, $"Computer asleep, or monitor held up, until {now:ddd HH:mm} ({(int)min / 60} h {(int)min % 60:00})"));
        }

        _lastPass = now;
        if (_dirty) Save(); // a failed write is tried again
    }

    private JournalEvent? Last(EventSource source) => _events.LastOrDefault(e => e.Source == source);

    private void Prune(DateTime now)
    {
        var sorted = _events.OrderBy(e => e.At).ToList(); // stable: same second, same order
        var keep = new[] { EventSource.Service, EventSource.Limit }.Select(s => sorted.LastOrDefault(e => e.Source == s)).ToList();
        _events = sorted.Where((e, i) => keep.Contains(e) || (e.At >= now.AddDays(-KeepDays) && i >= sorted.Count - MaxEvents)).ToList();
    }

    /// <summary>Reads events.txt. Until a read succeeds nothing is written over it.</summary>
    public void Load()
    {
        if (_loaded) return;
        try
        {
            if (_path is not null && File.Exists(_path)) _events.InsertRange(0, File.ReadAllLines(_path).Select(Parse).OfType<JournalEvent>());
            _loaded = true;
        }
        catch (Exception ex)
        {
            ReadFailures.Report(_path!, ex);
        }
    }

    private static JournalEvent? Parse(string line)
    {
        var f = line.Split('\t');
        return f.Length == 5
            && DateTime.TryParseExact(f[0], DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)
            && Enum.TryParse<EventKind>(f[1], out var kind) && Enum.IsDefined(kind)
            && Enum.TryParse<EventSource>(f[2], out var source) && Enum.IsDefined(source)
            ? new JournalEvent(at, kind, source, f[3], f[4])
            : null;
    }

    private void Save()
    {
        if (!_loaded) Load();
        if (!_loaded || _path is null) return;
        try
        {
            AtomicFile.WriteAllText(_path, string.Concat(_events.Select(e => string.Join(
                '\t', e.At.ToString(DateFormat, CultureInfo.InvariantCulture), e.Kind, e.Source, e.State, e.Text) + "\r\n")), new UTF8Encoding(false));
            _dirty = false;
        }
        catch (Exception ex)
        {
            ReadFailures.Report(_path, ex, reading: false);
        }
    }

    private static string Line(JournalEvent e) => e.At.ToString("ddd MMM d, HH':'mm", BzConstants.English) + "  " + e.Text;

    /// <summary>The list, the latest first.</summary>
    public string GetText() => _events.Count == 0
        ? "Nothing to show yet."
        : string.Join("\r\n", _events.AsEnumerable().Reverse().Select(e => (e.Kind == EventKind.Fault ? "! " : "  ") + Line(e)));

    // First and last moment of the chart
    private static (DateTime From, DateTime To) GetSpan(HistoryResult? hist, int period, DateTime now)
    {
        if (period <= 0 || hist is null) return (now.AddSeconds(-BzConstants.WindowSec), now);
        var p = Periods.At(period);
        var n = hist.Rates.Length;
        return (hist.First, p.ByMonth is { } byMonth ? byMonth ? hist.First.AddMonths(n) : hist.First.AddDays(n) : hist.First.AddSeconds((double)n * p.Step));
    }

    /// <summary>The marks of a chart <paramref name="w"/> wide.</summary>
    public static List<(float X, JournalEvent Event)> GetMarks(IEnumerable<JournalEvent> events, HistoryResult? hist, int period, int w, DateTime now)
    {
        var (from, to) = GetSpan(hist, period, now);
        return events.Where(e => e.At >= from && e.At < to && e.At <= now).Select(e => ((float)((e.At - from) / (to - from) * w), e)).ToList();
    }

    /// <summary>
    /// Tooltip text: the events within a few pixels of column <paramref name="x"/>; empty when there is none. When there are
    /// too many (in the view by month the 7 days are a few pixels), the faults are said first, then the latest.
    /// </summary>
    public static string GetHover(IEnumerable<(float X, JournalEvent Event)> marks, double x, int w)
    {
        const int max = 4;
        var near = marks.Where(m => Math.Abs(m.X - x) <= w / 54.0).Select(m => m.Event).ToList();
        var said = near.OrderByDescending(e => e.Kind == EventKind.Fault).ThenByDescending(e => e.At).Take(max).OrderBy(e => e.At);
        return string.Join("\r\n", said.Select(Line)) + (near.Count > max ? $"\r\n... and {near.Count - max} more" : "");
    }
}

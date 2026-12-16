using System.Globalization;
using System.Text;

namespace BackblazeMonitor.Core;

/// <summary>
/// Bytes sent per day, kept a little over a year in daily.txt ("yyyy-MM-dd bytes" per line): the 15-minute slots
/// only go back 7 days. A day only ever grows: once its logs have left the slots, its total stays. The days the tile did
/// not see come from <see cref="PastDays"/>; "complete yyyy-MM-dd" in the file says up to when that was done.
/// </summary>
public sealed class DailyTotals
{
    /// <summary>Days kept: 12 calendar months, and some room.</summary>
    public const int KeepDays = 400;

    private const string CompleteKey = "complete";

    private readonly string? _path;
    private readonly SortedDictionary<DateTime, double> _days = new();
    private bool _dirty;

    /// <param name="path">Path of daily.txt; <c>null</c> = memory only.</param>
    public DailyTotals(string? path) => _path = path;

    /// <summary>Bytes per day, oldest first.</summary>
    public IReadOnlyDictionary<DateTime, double> Days => _days;

    /// <summary>Whether the file has been read (or there is none): until then nothing is written.</summary>
    public bool Loaded { get; private set; }

    /// <summary>Day up to which the days not seen by the tile were filled in; <c>null</c> = never done.</summary>
    public DateTime? CompleteTo { get; private set; }

    /// <summary>Adds what <see cref="PastDays"/> found, and saves.</summary>
    public void Complete(IReadOnlyDictionary<DateTime, double> sums, DateTime upTo, DateTime now)
    {
        foreach (var (day, b) in sums)
        {
            if (day <= now && day >= now.Date.AddDays(-KeepDays)) Grow(day, b);
        }

        CompleteTo = upTo;
        _dirty = true;
        Save();
    }

    /// <summary>Takes the slots of all the logs into account, before any of them is dropped.</summary>
    public void Note(IEnumerable<IReadOnlyDictionary<long, double>> slotSets, DateTime now)
    {
        if (!Loaded) Load();
        var sums = new Dictionary<DateTime, double>();
        foreach (var slots in slotSets)
        {
            foreach (var (t, b) in slots)
            {
                if (t > now.Ticks || t <= 0) continue; // a clock that was ahead: never a day to come
                var day = new DateTime(t).Date;
                sums[day] = sums.GetValueOrDefault(day) + b;
            }
        }

        foreach (var (day, b) in sums) Grow(day, b);
        foreach (var old in _days.Keys.Where(d => d < now.Date.AddDays(-KeepDays)).ToList())
        {
            _days.Remove(old);
            _dirty = true;
        }
    }

    private void Grow(DateTime day, double bytes)
    {
        if (bytes <= _days.GetValueOrDefault(day)) return;
        _days[day] = bytes;
        _dirty = true;
    }

    // Until a read succeeds nothing is written: the file may hold a year that exists nowhere else
    private void Load()
    {
        if (_path is null)
        {
            Loaded = true;
            return;
        }

        string[] lines;
        try
        {
            lines = File.Exists(_path) ? File.ReadAllLines(_path) : Array.Empty<string>();
        }
        catch (Exception ex)
        {
            ReadFailures.Report(_path, ex);
            return;
        }

        Loaded = true;
        foreach (var line in lines)
        {
            var f = line.Split(' ');
            if (f.Length == 2
                && DateTime.TryParseExact(f[0], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
                && long.TryParse(f[1], NumberStyles.None, CultureInfo.InvariantCulture, out var b))
            {
                // What was counted meanwhile wins when it is larger
                if (b > _days.GetValueOrDefault(day)) _days[day] = b;
            }
            else if (f.Length == 2 && f[0] == CompleteKey
                && DateTime.TryParseExact(f[1], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var upTo))
            {
                CompleteTo = upTo;
            }
        }
    }

    /// <summary>Writes the file when something changed. A failure is reported and tried again at the next save.</summary>
    public void Save()
    {
        if (!Loaded) Load();
        if (!_dirty || !Loaded || _path is null) return;
        try
        {
            var text = string.Concat(_days.Select(d => string.Create(CultureInfo.InvariantCulture, $"{d.Key:yyyy-MM-dd} {d.Value:F0}\r\n")));
            if (CompleteTo is { } upTo) text = string.Create(CultureInfo.InvariantCulture, $"{CompleteKey} {upTo:yyyy-MM-dd}\r\n") + text;
            AtomicFile.WriteAllText(_path, text, new UTF8Encoding(false));
            _dirty = false;
        }
        catch (Exception ex)
        {
            ReadFailures.Report(_path, ex, reading: false);
        }
    }

    /// <summary>
    /// The last 30 days (one slot per day) or the last 12 calendar months, today included. The average runs from the
    /// first day on record: the days before are unknown, not empty.
    /// </summary>
    public HistoryResult Get(bool byMonth, DateTime now)
    {
        var n = byMonth ? 12 : 30;
        var first = byMonth ? new DateTime(now.Year, now.Month, 1).AddMonths(1 - n) : now.Date.AddDays(1 - n);
        var rates = new double[n];
        var bytes = new double[n];
        var labels = new string[n];
        var known = _days.Count == 0 ? now.Date : _days.Keys.First();
        double Seconds(DateTime a, DateTime b) => Math.Max(60.0, ((b < now ? b : now) - (a > known ? a : known)).TotalSeconds);

        for (var i = 0; i < n; i++)
        {
            var a = byMonth ? first.AddMonths(i) : first.AddDays(i);
            var b = byMonth ? a.AddMonths(1) : a.AddDays(1);
            foreach (var (day, v) in _days)
            {
                if (day >= a && day < b && day <= now) bytes[i] += v;
            }

            rates[i] = bytes[i] * 8 / Seconds(a, b);
            labels[i] = a.ToString(byMonth ? "MMMM yyyy" : "ddd, MMM d", BzConstants.English);
        }

        return new HistoryResult(rates, bytes.Sum(), Seconds(first, now), first, bytes, labels);
    }
}

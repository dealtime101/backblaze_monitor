using System.Buffers.Text;

namespace BackblazeMonitor.Core;

/// <summary>
/// Bytes sent per day from Backblaze's own record of finished files (bz_done_*.dat), which goes back to its
/// installation and is readable without administrator rights, unlike the zipped logs. One line per file or 10 MB
/// part: operation, UTC time, size, path, between tabs. Only the operation, the time and the size are used. Measured on
/// one machine, a day comes out up to 10 % under the transmission log, which also counts what was sent again.
/// </summary>
public static class DoneFiles
{
    private const int OpField = 1;
    private const int TimeField = 3;
    private const int SizeField = 12;

    /// <summary>
    /// Adds up, per local day, what was uploaded from <paramref name="from"/> on. Throws when a file cannot be read:
    /// a partial sum must not pass for the real one.
    /// </summary>
    public static Dictionary<DateTime, double> Read(string dir, DateTime from, TimeZoneInfo? zone = null)
    {
        var days = new Dictionary<DateTime, double>();
        if (!Directory.Exists(dir)) return days;
        foreach (var f in new DirectoryInfo(dir).GetFiles("bz_done_*.dat"))
        {
            if (f.LastWriteTime < from) continue;
            using var s = new FileStream(f.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1);
            Sum(s, days, from, zone ?? TimeZoneInfo.Local);
        }

        return days;
    }

    /// <summary>Same, for one file. These run to hundreds of MB: bytes are scanned, no text is built.</summary>
    /// <param name="bufferSize">Read size; a line longer than this is skipped.</param>
    public static void Sum(Stream stream, IDictionary<DateTime, double> days, DateTime from, TimeZoneInfo zone, int bufferSize = 1 << 20)
    {
        var buffer = new byte[bufferSize];
        var have = 0;
        long minute = -1; // last minute seen and its local day: neighbouring lines share it
        var day = DateTime.MinValue;
        int n;
        while ((n = stream.Read(buffer, have, buffer.Length - have)) > 0)
        {
            have += n;
            var start = 0;
            int nl;
            while ((nl = buffer.AsSpan(start, have - start).IndexOf((byte)'\n')) >= 0)
            {
                var line = buffer.AsSpan(start, nl);
                start += nl + 1;
                if (!TryParse(line, out var at, out var size)) continue;
                if (at / 100 != minute)
                {
                    if (!TryGetDay(at, zone, out var d)) continue;
                    (minute, day) = (at / 100, d);
                }

                if (day >= from) days[day] = (days.TryGetValue(day, out var old) ? old : 0) + size;
            }

            // What follows the last line end waits for the next read; at the end of the file, it is still being written
            buffer.AsSpan(start, have - start).CopyTo(buffer);
            have -= start;
            if (have == buffer.Length) have = 0;
        }
    }

    // "+" is an upload; "=" matched a copy already stored, "!" and "-" sent nothing
    private static bool TryParse(ReadOnlySpan<byte> line, out long at, out long size)
    {
        at = size = 0;
        for (var field = 0; field <= SizeField; field++)
        {
            var tab = line.IndexOf((byte)'\t');
            if (tab < 0) return false;
            var f = line[..tab];
            line = line[(tab + 1)..];
            if (field == OpField && !(f.Length == 1 && f[0] == '+')) return false;
            if (field == TimeField && !(f.Length == 14 && Utf8Parser.TryParse(f, out at, out int a) && a == 14)) return false;
            if (field == SizeField) return Utf8Parser.TryParse(f, out size, out int b) && b == f.Length && size > 0;
        }

        return false;
    }

    private static bool TryGetDay(long at, TimeZoneInfo zone, out DateTime day)
    {
        day = default;
        int y = (int)(at / 10_000_000_000), mo = (int)(at / 100_000_000 % 100), d = (int)(at / 1_000_000 % 100), h = (int)(at / 10_000 % 100), mi = (int)(at / 100 % 100);
        if (y < 2000 || y > 9000 || mo is < 1 or > 12 || d < 1 || d > DateTime.DaysInMonth(y, mo) || h > 23 || mi > 59) return false;
        day = TimeZoneInfo.ConvertTimeFromUtc(new DateTime(y, mo, d, h, mi, 0, DateTimeKind.Utc), zone).Date;
        return true;
    }
}

/// <summary>
/// Completes the daily totals with the days the tile did not see: everything up to a year back the first time, then
/// once a day what came since. The reading (up to some GB the first time) has its own low-priority thread; the totals
/// are only touched by the thread that calls <see cref="Tick"/>.
/// </summary>
public sealed class PastDays
{
    private readonly DailyTotals _daily;
    private readonly Func<DateTime, Dictionary<DateTime, double>> _read;
    private Task<Dictionary<DateTime, double>>? _running;
    private DateTime _runningFor;
    private DateTime _notBefore = DateTime.MinValue;

    /// <param name="read">Sums per day from a given day on (<see cref="DoneFiles.Read"/>).</param>
    public PastDays(DailyTotals daily, Func<DateTime, Dictionary<DateTime, double>> read)
    {
        _daily = daily;
        _read = read;
    }

    /// <summary>Called on every pass: starts a reading when one is due, takes its result once it is there.</summary>
    /// <exception cref="Exception">The reading failed: it is tried again in an hour.</exception>
    public void Tick(DateTime now)
    {
        if (_running is { } run)
        {
            if (!run.IsCompleted) return;
            _running = null;
            if (run.IsFaulted)
            {
                _notBefore = now.AddHours(1);
                throw run.Exception!.GetBaseException();
            }

            _daily.Complete(run.Result, _runningFor, now);
            return;
        }

        if (!_daily.Loaded || _daily.CompleteTo >= now.Date || (now < _notBefore && _notBefore - now <= TimeSpan.FromHours(1))) return;
        // One day more than needed: a line written around midnight
        var from = _daily.CompleteTo?.AddDays(-1) ?? now.Date.AddDays(-DailyTotals.KeepDays);
        _runningFor = now.Date;
        _running = Task.Factory.StartNew(
            () =>
            {
                Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
                return _read(from);
            },
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }
}

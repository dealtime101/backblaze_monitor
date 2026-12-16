namespace BackblazeMonitor.Core;

/// <summary>Finish time of an upload that goes through several limit time windows.</summary>
public static class FinishEstimate
{
    private const double MaxSeconds = 100 * 365.25 * 86400; // Formatting.FormatEta says "> 100 yr" from here

    /// <summary>
    /// Usual rate with no limit, in bytes per second: the average of the quarter hours of the last 7 days that sent
    /// something, outside the window in place. <c>null</c> under an hour of them: too little to be usual.
    /// </summary>
    /// <param name="slotSets">15-minute slots, one table per log.</param>
    /// <param name="inPlace">Window in place, whose hours are left out; <c>null</c> = none.</param>
    public static double? GetUsualRate(IEnumerable<IReadOnlyDictionary<long, double>> slotSets, Schedule? inPlace, DateTime now)
    {
        var current = HistoryCalculator.SlotStart(now); // still filling up: left out
        var from = now.AddDays(-7).Ticks;
        var slots = new Dictionary<long, double>();
        foreach (var (t, b) in slotSets.SelectMany(s => s))
        {
            if (t < from || t >= current || b <= 0) continue;
            var start = new DateTime(t);
            // Both ends: a quarter hour that straddles a switch is neither one nor the other
            if (inPlace is not null && (inPlace.BitsAt(start) > 0 || inPlace.BitsAt(start.AddMinutes(14)) > 0)) continue;
            slots[t] = slots.GetValueOrDefault(t) + b;
        }

        return slots.Count < 4 ? null : slots.Values.Sum() / (slots.Count * 900.0);
    }

    /// <summary>
    /// Seconds to send <paramref name="bytes"/>, one stretch of the windows after the other: at the usual rate outside
    /// them, at the lower of that rate and the limit inside.
    /// </summary>
    /// <param name="usual">Usual rate with no limit, bytes per second.</param>
    /// <param name="live">
    /// Average of the last 30 minutes, bytes per second, used until the next switch when all of it was measured since
    /// the last one; 0 = not used.
    /// </param>
    public static double GetSeconds(double bytes, Schedule window, double usual, double live, DateTime now)
    {
        // ponytail: wall-clock minutes, so the night of a clock change is an hour off; go through UTC if that ever matters
        double RateAt(DateTime t) => window.BitsAt(t) is > 0 and var bits ? Math.Min(usual, bits / 8.0) : usual;
        var last = window.LastSwitch(now);
        var useLive = live > 0 && (last is null || (now - last.Value).TotalSeconds >= BzConstants.WindowSec);
        double sec = 0, perWeek = 0;
        var week = new List<(double Rate, double Seconds)>();
        var at = now;
        if (useLive || window.NextSwitch(now) is null)
        {
            // Until the next switch, for good when there is none
            var rate = useLive ? live : RateAt(now);
            var left = window.NextSwitch(now) is { } first ? (first - now).TotalSeconds : double.PositiveInfinity;
            if (rate * left >= bytes) return Math.Min(bytes / rate, MaxSeconds);
            bytes -= rate * left;
            sec = left;
            at = now.AddSeconds(left);
        }

        for (var end = at.AddDays(7); at < end;)
        {
            var next = window.NextSwitch(at) is { } n && n < end ? n : end;
            week.Add((RateAt(at), (next - at).TotalSeconds));
            perWeek += RateAt(at) * (next - at).TotalSeconds;
            at = next;
        }

        // Every week sends the same: whole weeks go at once, under one is left for the stretches
        var weeks = Math.Floor(bytes / perWeek);
        bytes -= weeks * perWeek;
        sec += weeks * 7 * 86400;
        foreach (var (rate, seconds) in week)
        {
            if (rate * seconds >= bytes) return Math.Min(sec + bytes / rate, MaxSeconds);
            bytes -= rate * seconds;
            sec += seconds;
        }

        return Math.Min(sec, MaxSeconds);
    }

    /// <summary>
    /// Same, while the limit is lifted (<see cref="LimitBreak"/>): at full speed until the end of the break, then with the
    /// windows or the limit that comes back.
    /// </summary>
    /// <param name="window">Windows that come back; <c>null</c> = a fixed limit does.</param>
    /// <param name="backBits">That fixed limit, bits per second; 0 = none or not known.</param>
    /// <param name="usual">Usual rate, bytes per second. Under a fixed limit it was measured with it, so the live rate counts when it is higher.</param>
    /// <param name="until">End of the break, local time.</param>
    public static double GetBreakSeconds(double bytes, Schedule? window, double backBits, double usual, double live, DateTime until, DateTime now)
    {
        var rate = Math.Max(usual, live);
        var left = Math.Max(0, (until - now).TotalSeconds);
        if (rate * left >= bytes) return bytes / rate;
        bytes -= rate * left;
        var after = window is not null ? GetSeconds(bytes, window, rate, 0, now.AddSeconds(left)) : bytes / (backBits > 0 ? Math.Min(rate, backBits / 8) : rate);
        return Math.Min(left + after, MaxSeconds);
    }

    /// <summary>What the time window box says about the window being typed; empty when there is nothing to say.</summary>
    public static string GetPreview(string typed, long? bytes, double? usual, DateTime now) =>
        bytes > 0 && usual is { } rate && Schedule.Parse(typed) is { } window
            ? "With this window: " + Formatting.FormatEta(GetSeconds(bytes.Value, window, rate, 0, now), now) +
              "  -  with no limit: " + Formatting.FormatEta(bytes.Value / rate, now)
            : "";
}

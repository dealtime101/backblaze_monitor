namespace BackblazeMonitor.Core;

/// <summary>Finish time of an upload that goes through several limit time windows.</summary>
public static class FinishEstimate
{
    private const double WeekSeconds = 7 * 86400;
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
            if (inPlace is not null && (inPlace.Contains(start) || inPlace.Contains(start.AddMinutes(14)))) continue;
            slots[t] = slots.GetValueOrDefault(t) + b;
        }

        return slots.Count < 4 ? null : slots.Values.Sum() / (slots.Count * 900.0);
    }

    /// <summary>
    /// Seconds to send <paramref name="bytes"/>, one stretch of the window after the other: at the usual rate outside
    /// it, at the lower of that rate and the limit inside.
    /// </summary>
    /// <param name="usual">Usual rate with no limit, bytes per second.</param>
    /// <param name="live">
    /// Average of the last 30 minutes, bytes per second, used until the next switch when all of it was measured since
    /// the last one; 0 = not used.
    /// </param>
    public static double GetSeconds(double bytes, Schedule window, double usual, double live, DateTime now)
    {
        // ponytail: wall-clock minutes, so the night of a clock change is an hour off; go through UTC if that ever matters
        var limited = Math.Min(usual, window.Bits / 8.0);
        var useLive = live > 0 && (now - window.LastSwitch(now)).TotalSeconds >= BzConstants.WindowSec;
        var limitedSec = System.Numerics.BitOperations.PopCount((uint)window.Days) * ((window.End - window.Start + 1440) % 1440) * 60.0;
        var perWeek = limited * limitedSec + usual * (WeekSeconds - limitedSec);

        double sec = 0;
        while (true)
        {
            var next = window.NextSwitch(now);
            var left = (next - now).TotalSeconds;
            var rate = useLive ? live : window.Contains(now) ? limited : usual;
            if (rate * left >= bytes) return Math.Min(sec + bytes / rate, MaxSeconds);
            bytes -= rate * left;
            sec += left;
            now = next;
            useLive = false;
            // Every week sends the same: whole weeks go at once, under one is left for the stretches
            var weeks = Math.Floor(bytes / perWeek);
            bytes -= weeks * perWeek;
            sec += weeks * WeekSeconds;
            if (sec >= MaxSeconds) return MaxSeconds;
        }
    }

    /// <summary>What the time window box says about the window being typed; empty when there is nothing to say.</summary>
    public static string GetPreview(string typed, long? bytes, double? usual, DateTime now) =>
        bytes > 0 && usual is { } rate && Schedule.Parse(typed) is { } window
            ? "With this window: " + Formatting.FormatEta(GetSeconds(bytes.Value, window, rate, 0, now), now) +
              "  -  with no limit: " + Formatting.FormatEta(bytes.Value / rate, now)
            : "";
}

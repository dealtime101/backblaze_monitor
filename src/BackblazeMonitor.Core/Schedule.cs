using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace BackblazeMonitor.Core;

/// <summary>
/// One limit time window such as "08:00-22:00=3": 3 Mbps from 8 am to 10 pm. An end earlier than the start wraps past
/// midnight, 24:00 is the end of the day. Days may follow ("08:00-22:00=3 Mon,Tue"): those the window starts on, so a
/// Friday window past midnight ends on Saturday. No day = every day.
/// </summary>
/// <param name="Start">Start, in minutes of the day.</param>
/// <param name="End">End, in minutes of the day (1440 = 24:00).</param>
/// <param name="Mbps">Limit during the window, in Mbps (1 to 99).</param>
/// <param name="Days">Days the window starts on: bit 0 = Sunday, as <see cref="DayOfWeek"/>.</param>
public sealed record LimitWindow(int Start, int End, int Mbps, int Days = LimitWindow.EveryDay)
{
    /// <summary>Mask of the seven days.</summary>
    public const int EveryDay = 127;

    /// <summary>The days in the order they are shown and written, with their bit in <see cref="Days"/>.</summary>
    public static readonly IReadOnlyList<(string Name, DayOfWeek Day, int Bit)> Week =
        Enumerable.Range(1, 7).Select(i => (DayOfWeek)(i % 7)).Select(d => (d.ToString()[..3], d, 1 << (int)d)).ToList();

    private static readonly Regex Spec = new(
        @"^\s*([0-9]{1,2}):([0-9]{2})\s*-\s*([0-9]{1,2}):([0-9]{2})\s*=\s*([0-9]{1,2})((?:[\s,]+(?:Mon|Tue|Wed|Thu|Fri|Sat|Sun))*)\s*$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    /// <summary>Parses a window specification. Invalid yields <c>null</c>.</summary>
    public static LimitWindow? Parse(string? spec)
    {
        var m = Spec.Match(spec ?? "");
        if (!m.Success) return null;
        var g = new int[5];
        for (var i = 0; i < 5; i++) g[i] = int.Parse(m.Groups[i + 1].Value, CultureInfo.InvariantCulture);
        int h1 = g[0], m1 = g[1], h2 = g[2], m2 = g[3], n = g[4];
        var start = h1 * 60 + m1;
        var end = h2 * 60 + m2;
        if (h1 > 23 || m1 > 59 || m2 > 59 || end > 1440 || n < 1 || start == end) return null;
        var named = m.Groups[6].Value;
        var days = Week.Where(d => named.Contains(d.Name, StringComparison.OrdinalIgnoreCase)).Sum(d => d.Bit);
        return new LimitWindow(start, end, n, days == 0 ? EveryDay : days);
    }

    /// <summary>A specification with no day in it, completed with <paramref name="days"/>. No day at all gives a text <see cref="Parse"/> rejects.</summary>
    public static string WithDays(string spec, int days) =>
        days == EveryDay || string.IsNullOrWhiteSpace(spec) ? spec
        : spec + " " + (days == 0 ? "no day" : string.Join(",", Week.Where(d => (days & d.Bit) != 0).Select(d => d.Name)));

    /// <summary>The normalised text without the days: "08:05-22:00=3".</summary>
    public string Hours => string.Create(CultureInfo.InvariantCulture, $"{Start / 60:00}:{Start % 60:00}-{End / 60:00}:{End % 60:00}={Mbps}");

    /// <summary>The normalised text.</summary>
    public string Text => WithDays(Hours, Days);

    /// <summary>True if <paramref name="t"/> falls within the window.</summary>
    public bool Contains(DateTime t)
    {
        var minute = t.Hour * 60 + t.Minute;
        if (Start > End && minute < End) t = t.AddDays(-1); // the end of the window the day before started
        else if (minute < Start || (Start < End && minute >= End)) return false;
        return StartsOn(t);
    }

    /// <summary>Whether the window starts on that day.</summary>
    public bool StartsOn(DateTime day) => (Days & (1 << (int)day.DayOfWeek)) != 0;
}

/// <summary>
/// The limit time windows in place: one or several, no limit the rest of the time. Where two overlap the lower limit
/// holds.
/// </summary>
public sealed class Schedule : IEquatable<Schedule>
{
    /// <summary>Most windows accepted: the installation has to fit in a Windows command line.</summary>
    public const int MaxWindows = 7;

    private Schedule(IReadOnlyList<LimitWindow> windows)
    {
        Windows = windows;
        Text = string.Join("; ", windows.Select(w => w.Text));
    }

    /// <summary>The windows, at least one.</summary>
    public IReadOnlyList<LimitWindow> Windows { get; }

    /// <summary>Normalised text, the form saved in settings.txt: "08:00-22:00=3 Mon,Tue; 00:00-24:00=10 Sat,Sun".</summary>
    public string Text { get; }

    /// <summary>Parses windows separated by ";", empty ones skipped. <c>null</c> when one is invalid, or with none or too many.</summary>
    public static Schedule? Parse(string? spec)
    {
        var windows = (spec ?? "").Split(';').Where(p => !string.IsNullOrWhiteSpace(p)).Select(LimitWindow.Parse).ToList();
        return windows.Count is 0 or > MaxWindows || windows.Contains(null) ? null : new Schedule(windows!);
    }

    /// <summary>Limit at <paramref name="t"/>, bits per second; 0 = none.</summary>
    public long BitsAt(DateTime t) => Windows.Where(w => w.Contains(t)).Select(w => w.Mbps * 1_000_000L).DefaultIfEmpty(0).Min();

    // When the limit changes, in order, from 8 days before to 8 days after: a week repeats, so one that has a change
    // has it on each side. None when the same limit holds all the time.
    private IEnumerable<DateTime> SwitchesAround(DateTime now) =>
        Enumerable.Range(-8, 17).Select(i => now.Date.AddDays(i))
            .SelectMany(day => Windows.Where(w => w.StartsOn(day))
                .SelectMany(w => new[] { day.AddMinutes(w.Start), day.AddMinutes(w.Start < w.End ? w.End : w.End + 1440) }))
            .Distinct().Order()
            .Where(t => BitsAt(t) != BitsAt(t.AddMinutes(-1)));

    /// <summary>When the limit changes next; <c>null</c> = never, the same one holds all the time.</summary>
    public DateTime? NextSwitch(DateTime now) => SwitchesAround(now).Where(t => t > now).Select(t => (DateTime?)t).FirstOrDefault();

    /// <summary>When the limit last changed; <c>null</c> = never.</summary>
    public DateTime? LastSwitch(DateTime now) => SwitchesAround(now).Where(t => t <= now).Select(t => (DateTime?)t).LastOrDefault();

    /// <summary>Next switch, shown next to the menu: "22:00 -&gt; none", or its day when it is over 24 h away: "Mon -&gt; 3 Mbps".</summary>
    public string GetNext(DateTime now)
    {
        if (NextSwitch(now) is not { } at) return Label(BitsAt(now));
        var when = at - now > TimeSpan.FromDays(1) ? at.DayOfWeek.ToString()[..3] : at.ToString("HH':'mm", CultureInfo.InvariantCulture);
        return when + " -> " + Label(BitsAt(at));
    }

    private static string Label(long bits) => bits == 0 ? "none" : string.Create(CultureInfo.InvariantCulture, $"{bits / 1_000_000} Mbps");

    /// <summary>
    /// Whether the policy in place (<paramref name="bits"/>, -1 = not read yet) is what the windows want now.
    /// Near a switch (5 min either side) the task may not have run yet: not a fault. False when the window
    /// is saved but its effect does not follow, e.g. the SYSTEM task was deleted by hand (BAC466.46).
    /// </summary>
    public bool IsApplied(DateTime now, double bits)
    {
        if (bits < 0) return true;
        var minute = now.Date.AddMinutes(now.Hour * 60 + now.Minute);
        var near = TimeSpan.FromMinutes(5);
        if (minute - LastSwitch(minute) < near || NextSwitch(minute) - minute < near) return true;
        return Math.Abs(bits - BitsAt(now)) < 8;
    }

    /// <inheritdoc/>
    public bool Equals(Schedule? other) => other is not null && Text == other.Text;

    /// <inheritdoc/>
    public override bool Equals(object? obj) => Equals(obj as Schedule);

    /// <inheritdoc/>
    public override int GetHashCode() => Text.GetHashCode(StringComparison.Ordinal);
}

/// <summary>Command text for the SYSTEM scheduled task that maintains a time window.</summary>
public static class ScheduleCommands
{
    /// <summary>
    /// What the task runs on each trigger: the state wanted NOW, not the trigger's own, so a late wake-up
    /// (StartWhenAvailable) or two missed switches still land on the right state. +30 s: a trigger that
    /// fires a fraction of a second early must not keep the old state until the next one. Set if the
    /// policy exists: no unlimited gap between a removal and a creation. The triggers are daily whatever the days of
    /// the window: on the others this finds nothing to do. Same test as <see cref="LimitWindow.Contains"/>.
    /// </summary>
    public static string GetCommand(Schedule s)
    {
        var q = BzConstants.QosName;
        var windows = string.Join(", ", s.Windows.Select(w => string.Create(
            CultureInfo.InvariantCulture,
            $"@{{ Start = {w.Start}; End = {w.End}; Days = {string.Join(", ", Enumerable.Range(0, 7).Where(d => (w.Days & (1 << d)) != 0))}; Bits = {w.Mbps * 1_000_000L} }}")));
        return "function Test-InSchedule { param($s, [DateTime]$t) $m = $t.Hour * 60 + $t.Minute; " +
               "if ($s.Start -gt $s.End -and $m -lt $s.End) { $t = $t.AddDays(-1) } " +
               "elseif ($m -lt $s.Start -or ($s.Start -lt $s.End -and $m -ge $s.End)) { return $false } " +
               "return ($s.Days -contains [int]$t.DayOfWeek) }\r\n" +
               "$d = (Get-Date).AddSeconds(30)\r\n$bits = 0\r\n" +
               $"foreach ($s in @({windows})) {{ if ((Test-InSchedule $s $d) -and ($bits -eq 0 -or $s.Bits -lt $bits)) {{ $bits = $s.Bits }} }}\r\n" +
               "if ($bits -gt 0) {\r\n" +
               $"    if (Get-NetQosPolicy -Name '{q}' -ErrorAction SilentlyContinue) {{\r\n" +
               $"        Set-NetQosPolicy -Name '{q}' -ThrottleRateActionBitsPerSecond $bits -ErrorAction Stop }}\r\n" +
               $"    else {{ New-NetQosPolicy -Name '{q}' -AppPathNameMatchCondition '{BzConstants.QosAppName}' " +
               $"-NetworkProfile All -ThrottleRateActionBitsPerSecond $bits -ErrorAction Stop | Out-Null }} }}\r\n" +
               $"elseif (Get-NetQosPolicy -Name '{q}' -ErrorAction SilentlyContinue) {{ Remove-NetQosPolicy -Name '{q}' -Confirm:$false -ErrorAction Stop }}";
    }

    /// <summary>
    /// Installed in a single elevation: the task (inline command, nothing to read from a folder the user
    /// can write to; powershell by its full path), then the wanted state right away. Triggers in LOCAL
    /// time: with the "Z" that New-ScheduledTaskTrigger writes, 22:00 would fire at 21:00 in standard time.
    /// </summary>
    /// <param name="s">The windows.</param>
    /// <param name="today">Today's date (its time of day is ignored).</param>
    /// <param name="psHome">PowerShell home folder (PowerShell's $PSHOME).</param>
    /// <param name="sid">SID of the tile's user, who may then read the task's state (a SYSTEM task is hidden from others); empty = not given.</param>
    public static string GetSetup(Schedule s, DateTime today, string psHome = BzPaths.DefaultPsHome, string sid = "")
    {
        var cmd = GetCommand(s);
        var enc = EncodedCommand.Encode(cmd);
        var day = today.Date;
        var at = string.Join(", ", s.Windows.SelectMany(w => new[] { w.Start, w.End % 1440 }).Distinct()
            .Select(m => "'" + day.AddMinutes(m).ToString("s", CultureInfo.InvariantCulture) + "'"));
        return "try {\r\n" +
               $"$t = {at} | ForEach-Object {{ $x = New-ScheduledTaskTrigger -Daily -At $_; $x.StartBoundary = $_; $x }}\r\n" +
               $"$a = New-ScheduledTaskAction -Execute '{AgentCommands.EscapeSingleQuoted(psHome)}\\powershell.exe' -Argument '-NoProfile -NonInteractive -EncodedCommand {enc}'\r\n" +
               "$o = New-ScheduledTaskSettingsSet -StartWhenAvailable -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit (New-TimeSpan -Minutes 5)\r\n" +
               $"Register-ScheduledTask -TaskName '{BzConstants.ScheduleTask}' -Trigger $t -Action $a -Settings $o " +
               "-User 'SYSTEM' -RunLevel Highest -Force -ErrorAction Stop | Out-Null\r\n" +
               // Read only, for the diagnostic; the windows work without it, so a failure here is not one of theirs
               (AgentCommands.IsSid(sid)
                   ? "try { $c = New-Object -ComObject Schedule.Service; $c.Connect(); " +
                     $"$c.GetFolder('\\').GetTask('{BzConstants.ScheduleTask}').SetSecurityDescriptor('D:(A;;FA;;;SY)(A;;FA;;;BA)(A;;GR;;;{sid})', 0) }} catch {{ }}\r\n"
                   : "") +
               $"{LimitBreak.Forget}\r\n{cmd}\r\nexit 0 }} catch {{ exit 1 }}";
    }
}

/// <summary>Encoding of a command for <c>powershell -EncodedCommand</c> (immune to quoting problems).</summary>
public static class EncodedCommand
{
    /// <summary>Base64 of the UTF-16LE bytes of the command.</summary>
    public static string Encode(string command) => Convert.ToBase64String(Encoding.Unicode.GetBytes(command));

    /// <summary>Inverse of <see cref="Encode"/>.</summary>
    public static string Decode(string encoded) => Encoding.Unicode.GetString(Convert.FromBase64String(encoded));
}

using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace BackblazeMonitor.Core;

/// <summary>
/// A limit time window such as "08:00-22:00=3": 3 Mbps from 8 am to 10 pm, no limit the rest of the time.
/// An end earlier than the start wraps past midnight. Days may follow ("08:00-22:00=3 Mon,Tue"): those the window
/// starts on, so a Friday window past midnight ends on Saturday. No day = every day.
/// </summary>
/// <param name="Start">Start, in minutes of the day.</param>
/// <param name="End">End, in minutes of the day.</param>
/// <param name="Mbps">Limit during the window, in Mbps (1 to 99).</param>
/// <param name="Text">Normalised text ("08:05-22:00=3"), the form saved in settings.txt.</param>
/// <param name="Days">Days the window starts on: bit 0 = Sunday, as <see cref="DayOfWeek"/>.</param>
public sealed record Schedule(int Start, int End, int Mbps, string Text, int Days = Schedule.EveryDay)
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
    public static Schedule? Parse(string? spec)
    {
        var m = Spec.Match(spec ?? "");
        if (!m.Success) return null;
        var g = new int[5];
        for (var i = 0; i < 5; i++) g[i] = int.Parse(m.Groups[i + 1].Value, CultureInfo.InvariantCulture);
        int h1 = g[0], m1 = g[1], h2 = g[2], m2 = g[3], n = g[4];
        if (h1 > 23 || h2 > 23 || m1 > 59 || m2 > 59 || n < 1) return null;
        var start = h1 * 60 + m1;
        var end = h2 * 60 + m2;
        if (start == end) return null;
        var text = string.Create(CultureInfo.InvariantCulture, $"{h1:00}:{m1:00}-{h2:00}:{m2:00}={n}");
        var named = m.Groups[6].Value;
        var days = Week.Where(d => named.Contains(d.Name, StringComparison.OrdinalIgnoreCase)).Sum(d => d.Bit);
        if (days == 0) days = EveryDay;
        return new Schedule(start, end, n, WithDays(text, days), days);
    }

    /// <summary>A specification with no day in it, completed with <paramref name="days"/>. No day at all gives a text <see cref="Parse"/> rejects.</summary>
    public static string WithDays(string spec, int days) =>
        days == EveryDay || string.IsNullOrWhiteSpace(spec) ? spec
        : spec + " " + (days == 0 ? "no day" : string.Join(",", Week.Where(d => (days & d.Bit) != 0).Select(d => d.Name)));

    /// <summary>The text without its days.</summary>
    public string Hours => Text.Split(' ')[0];

    /// <summary>True if <paramref name="t"/> falls within the window.</summary>
    public bool Contains(DateTime t)
    {
        var minute = t.Hour * 60 + t.Minute;
        if (Start > End && minute < End) t = t.AddDays(-1); // the end of the window the day before started
        else if (minute < Start || (Start < End && minute >= End)) return false;
        return StartsOn(t);
    }

    private bool StartsOn(DateTime day) => (Days & (1 << (int)day.DayOfWeek)) != 0;

    // Starts and ends in order, from 8 days before to 8 days after: at least one on each side, even with a single day
    private IEnumerable<DateTime> SwitchesAround(DateTime now)
    {
        for (var i = -8; i <= 8; i++)
        {
            var day = now.Date.AddDays(i);
            if (!StartsOn(day)) continue;
            yield return day.AddMinutes(Start);
            yield return day.AddMinutes(Start < End ? End : End + 1440);
        }
    }

    /// <summary>When the limit comes on or goes off next.</summary>
    public DateTime NextSwitch(DateTime now) => SwitchesAround(now).First(t => t > now);

    /// <summary>When the limit last came on or went off.</summary>
    public DateTime LastSwitch(DateTime now) => SwitchesAround(now).Last(t => t <= now);

    /// <summary>Next switch, shown next to the menu: "22:00 -&gt; none", or its day when it is over 24 h away: "Mon -&gt; 3 Mbps".</summary>
    public string GetNext(DateTime now)
    {
        var at = NextSwitch(now);
        var when = at - now > TimeSpan.FromDays(1) ? at.DayOfWeek.ToString()[..3] : at.ToString("HH':'mm", CultureInfo.InvariantCulture);
        return string.Create(CultureInfo.InvariantCulture, $"{when} -> {(Contains(now) ? "none" : $"{Mbps} Mbps")}");
    }

    /// <summary>
    /// Whether the policy in place (<paramref name="bits"/>, -1 = not read yet) is what the window wants now.
    /// Near a switch (5 min either side) the task may not have run yet: not a fault. False when the window
    /// is saved but its effect does not follow, e.g. the SYSTEM task was deleted by hand (BAC466.46).
    /// </summary>
    public bool IsApplied(DateTime now, double bits)
    {
        if (bits < 0) return true;
        var minute = now.Date.AddMinutes(now.Hour * 60 + now.Minute);
        var near = TimeSpan.FromMinutes(5);
        if (minute - LastSwitch(minute) < near || NextSwitch(minute) - minute < near) return true;
        var want = Contains(now) ? (double)Bits : 0;
        return Math.Abs(bits - want) < 8;
    }

    /// <summary>Bits per second applied during the window.</summary>
    public long Bits => Mbps * 1_000_000L;
}

/// <summary>Command text for the SYSTEM scheduled task that maintains a time window.</summary>
public static class ScheduleCommands
{
    /// <summary>
    /// What the task runs on each trigger: the state wanted NOW, not the trigger's own, so a late wake-up
    /// (StartWhenAvailable) or two missed switches still land on the right state. +30 s: a trigger that
    /// fires a fraction of a second early must not keep the old state until the next one. Set if the
    /// policy exists: no unlimited gap between a removal and a creation. The triggers are daily whatever the days of
    /// the window: on the others this finds nothing to do. Same test as <see cref="Schedule.Contains"/>.
    /// </summary>
    public static string GetCommand(Schedule s)
    {
        var bits = s.Bits.ToString(CultureInfo.InvariantCulture);
        var q = BzConstants.QosName;
        var days = string.Join(", ", Enumerable.Range(0, 7).Where(d => (s.Days & (1 << d)) != 0));
        return "function Test-InSchedule { param($s, [DateTime]$t) $m = $t.Hour * 60 + $t.Minute; " +
               "if ($s.Start -gt $s.End -and $m -lt $s.End) { $t = $t.AddDays(-1) } " +
               "elseif ($m -lt $s.Start -or ($s.Start -lt $s.End -and $m -ge $s.End)) { return $false } " +
               "return ($s.Days -contains [int]$t.DayOfWeek) }\r\n" +
               "$d = (Get-Date).AddSeconds(30)\r\n" +
               $"if (Test-InSchedule @{{ Start = {s.Start}; End = {s.End}; Days = {days} }} $d) {{\r\n" +
               $"    if (Get-NetQosPolicy -Name '{q}' -ErrorAction SilentlyContinue) {{\r\n" +
               $"        Set-NetQosPolicy -Name '{q}' -ThrottleRateActionBitsPerSecond {bits} -ErrorAction Stop }}\r\n" +
               $"    else {{ New-NetQosPolicy -Name '{q}' -AppPathNameMatchCondition '{BzConstants.QosAppName}' " +
               $"-NetworkProfile All -ThrottleRateActionBitsPerSecond {bits} -ErrorAction Stop | Out-Null }} }}\r\n" +
               $"elseif (Get-NetQosPolicy -Name '{q}' -ErrorAction SilentlyContinue) {{ Remove-NetQosPolicy -Name '{q}' -Confirm:$false -ErrorAction Stop }}";
    }

    /// <summary>
    /// Installed in a single elevation: the task (inline command, nothing to read from a folder the user
    /// can write to; powershell by its full path), then the wanted state right away. Triggers in LOCAL
    /// time: with the "Z" that New-ScheduledTaskTrigger writes, 22:00 would fire at 21:00 in standard time.
    /// </summary>
    /// <param name="s">The window.</param>
    /// <param name="today">Today's date (its time of day is ignored).</param>
    /// <param name="psHome">PowerShell home folder (PowerShell's $PSHOME).</param>
    public static string GetSetup(Schedule s, DateTime today, string psHome = BzPaths.DefaultPsHome)
    {
        var cmd = GetCommand(s);
        var enc = EncodedCommand.Encode(cmd);
        var day = today.Date;
        var at = string.Join(", ", new[] { s.Start, s.End }
            .Select(m => "'" + day.AddMinutes(m).ToString("s", CultureInfo.InvariantCulture) + "'"));
        return "try {\r\n" +
               $"$t = {at} | ForEach-Object {{ $x = New-ScheduledTaskTrigger -Daily -At $_; $x.StartBoundary = $_; $x }}\r\n" +
               $"$a = New-ScheduledTaskAction -Execute '{AgentCommands.EscapeSingleQuoted(psHome)}\\powershell.exe' -Argument '-NoProfile -NonInteractive -EncodedCommand {enc}'\r\n" +
               "$o = New-ScheduledTaskSettingsSet -StartWhenAvailable -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit (New-TimeSpan -Minutes 5)\r\n" +
               $"Register-ScheduledTask -TaskName '{BzConstants.ScheduleTask}' -Trigger $t -Action $a -Settings $o " +
               "-User 'SYSTEM' -RunLevel Highest -Force -ErrorAction Stop | Out-Null\r\n" +
               $"{cmd}\r\nexit 0 }} catch {{ exit 1 }}";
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

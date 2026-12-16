using System.Globalization;

namespace BackblazeMonitor.Core;

/// <summary>
/// The limit lifted for a few hours, then back by itself. Windows brings it back, not the tile: a SYSTEM task that runs
/// once, at the end (as soon as a computer that was off starts again, or somebody signs in), so closing the tile or restarting changes nothing.
/// Meanwhile the task of the time windows is disabled, or its next switch would end the break. What has to come back is
/// in the description of the new task: the fixed limit, unless there are time windows, which then decide.
/// </summary>
public static class LimitBreak
{
    /// <summary>Durations offered, in hours. The agent accepts no other.</summary>
    public static readonly IReadOnlyList<int> Hours = new[] { 1, 2, 4 };

    /// <summary>Time left to the task after the end, before the tile says the break is over and reads the limit again.</summary>
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(30);

    private const string F = BzConstants.BreakTask;
    private const string W = BzConstants.ScheduleTask;
    private const string Q = BzConstants.QosName;

    /// <summary>The request sent to the agent; 0 hours = the limit back now.</summary>
    public static string Request(int hours) =>
        hours == 0 || Hours.Contains(hours) ? "free " + hours.ToString(CultureInfo.InvariantCulture) : throw new ArgumentOutOfRangeException(nameof(hours));

    /// <summary>Removes the task: to run when another limit is chosen, which ends the break.</summary>
    public const string Forget = $"Unregister-ScheduledTask -TaskName '{F}' -Confirm:$false -ErrorAction SilentlyContinue; ";

    /// <summary>
    /// What the task runs once the break is over. The command of the windows is waited for: the limit is back when the task is gone. The task goes
    /// last, so a failure leaves it there.
    /// </summary>
    public static string GetRestore() =>
        $"$x = Get-ScheduledTask -TaskName '{F}' -ErrorAction Stop\r\n" +
        $"$w = Get-ScheduledTask -TaskName '{W}' -ErrorAction SilentlyContinue\r\n" +
        "if ($w) {\r\n" +
        $"Enable-ScheduledTask -TaskName '{W}' -ErrorAction Stop | Out-Null\r\n" +
        "$p = Start-Process $w.Actions[0].Execute -ArgumentList $w.Actions[0].Arguments -WindowStyle Hidden -Wait -PassThru\r\n" +
        "if ($p.ExitCode) { throw 'time window' }\r\n" +
        "} else {\r\n" +
        "$bits = [int64]$x.Description\r\n" +
        $"if ($bits -gt 0) {{ if (Get-NetQosPolicy -Name '{Q}' -ErrorAction SilentlyContinue) {{ Set-NetQosPolicy -Name '{Q}' -ThrottleRateActionBitsPerSecond $bits -ErrorAction Stop }} " +
        $"else {{ New-NetQosPolicy -Name '{Q}' -AppPathNameMatchCondition '{BzConstants.QosAppName}' -NetworkProfile All -ThrottleRateActionBitsPerSecond $bits -ErrorAction Stop | Out-Null }} }}\r\n" +
        "}\r\n" +
        $"Unregister-ScheduledTask -TaskName '{F}' -Confirm:$false -ErrorAction Stop";

    /// <summary>Puts <see cref="GetRestore"/> in <c>$c</c>, where the two scripts below expect it.</summary>
    private static string GetWayBack() => $"$c = '{AgentCommands.EscapeSingleQuoted(GetRestore())}'\r\n";

    /// <summary>
    /// Lifts the limit for <c>$h</c> hours. The way back first, the limit last: a failure in between puts things back. A
    /// break already running is replaced, and what it had to bring back is kept. Windows waits some ten minutes before it runs
    /// a task missed while the computer was off: the starts and sign-ins run it too, and before the end it does nothing.
    /// </summary>
    public static string GetBody() =>
        $"$q = Get-NetQosPolicy -Name '{Q}' -ErrorAction SilentlyContinue; " +
        $"$x = Get-ScheduledTask -TaskName '{F}' -ErrorAction SilentlyContinue; " +
        $"$w = Get-ScheduledTask -TaskName '{W}' -ErrorAction SilentlyContinue; " +
        "$k = if ($x) { $x.Description } elseif ($q) { [string][int64]$q.ThrottleRateAction } else { '0' }\r\n" +
        "$u = [DateTime]::UtcNow.AddHours($h).AddSeconds(-5).Ticks\r\n" +
        "$e = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes(\"if ([DateTime]::UtcNow.Ticks -lt $u) { exit 0 }`r`n\" + $c))\r\n" +
        "try {\r\n" +
        $"Register-ScheduledTask -TaskName '{F}' -Description $k -Trigger (New-ScheduledTaskTrigger -Once -At (Get-Date).AddHours($h)), (New-ScheduledTaskTrigger -AtStartup), (New-ScheduledTaskTrigger -AtLogOn) " +
        "-Action (New-ScheduledTaskAction -Execute \"$PSHOME\\powershell.exe\" -Argument \"-NoProfile -NonInteractive -EncodedCommand $e\") " +
        "-Settings (New-ScheduledTaskSettingsSet -StartWhenAvailable -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit (New-TimeSpan -Minutes 5)) " +
        "-User 'SYSTEM' -RunLevel Highest -Force -ErrorAction Stop | Out-Null\r\n" +
        $"if ($w) {{ Disable-ScheduledTask -TaskName '{W}' -ErrorAction Stop | Out-Null }}\r\n" +
        $"if ($q) {{ Remove-NetQosPolicy -Name '{Q}' -Confirm:$false -ErrorAction Stop }}\r\n" +
        "} catch { $y = $_; if (-not $x) { " +
        $"if ($w) {{ Enable-ScheduledTask -TaskName '{W}' -ErrorAction SilentlyContinue | Out-Null }}; {Forget}}}; throw $y }}\r\n";

    /// <summary>Ends the break now: does here what the task was to do.</summary>
    public static string GetResume() =>
        $"if (Get-ScheduledTask -TaskName '{F}' -ErrorAction SilentlyContinue) {{ . ([scriptblock]::Create($c)) }}\r\n";

    /// <summary>The lines of the agent: a closed list, like its other requests.</summary>
    public static string GetAgentLines() =>
        GetWayBack() +
        $"if ($r -cin {string.Join(", ", Hours.Select(h => "'" + Request(h) + "'"))}) {{ $h = [int]$r.Substring(5)\r\n{GetBody()}exit 0 }}\r\n" +
        $"if ($r -ceq '{Request(0)}') {{ {GetResume()}exit 0 }}\r\n";

    /// <summary>The same, for the route with a UAC prompt.</summary>
    public static string GetElevatedScript(int hours) =>
        "try { " + GetWayBack() + (hours == 0 ? GetResume() : string.Create(CultureInfo.InvariantCulture, $"$h = {hours}\r\n") + GetBody()) + "exit 0 } catch { exit 1 }";

    /// <summary>Whether the tile still has to say that the limit is lifted.</summary>
    /// <param name="until">End saved in the settings, UTC; one that no duration can give (a clock that was wrong) is none.</param>
    public static bool IsActive(DateTime? until, DateTime nowUtc) =>
        until is { } u && nowUtc < u + Grace && u - nowUtc <= TimeSpan.FromHours(Hours.Max()) + Grace;

    /// <summary>Time left: "1 h 59 left", "12 min left".</summary>
    public static string Left(DateTime until, DateTime nowUtc)
    {
        var min = (int)Math.Ceiling((until - nowUtc).TotalMinutes);
        return min <= 0 ? "ending..."
            : min < 60 ? string.Create(CultureInfo.InvariantCulture, $"{min} min left")
            : string.Create(CultureInfo.InvariantCulture, $"{min / 60} h {min % 60:00} left");
    }

    /// <summary>Label of a duration in the menu.</summary>
    public static string Label(int hours) => hours == 1 ? "1 hour" : string.Create(CultureInfo.InvariantCulture, $"{hours} hours");

    /// <summary>Text of the menu entry.</summary>
    public static string MenuText(DateTime? until, DateTime nowUtc) =>
        IsActive(until, nowUtc) ? "No limit: " + Left(until!.Value, nowUtc) : "No limit for";

    /// <summary>Notice when it did not work: the tile may be hidden.</summary>
    public static ActionNotice? GetNotice(int hours, ActionOutcome outcome)
    {
        var what = hours == 0 ? "Limit back" : "No limit";
        return outcome switch
        {
            ActionOutcome.Done => null,
            ActionOutcome.Cancelled => new ActionNotice(what + " cancelled", "UAC prompt declined.", false),
            ActionOutcome.Unknown => new ActionNotice(what + " not finished", "Still running in the background, result unknown.", false),
            _ => new ActionNotice(what + " failed", "The limit was not changed.", true),
        };
    }
}

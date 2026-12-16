using Xunit;

namespace BackblazeMonitor.Core.Tests;

public class LimitBreakTests
{
    private static readonly DateTime Now = new(2026, 12, 16, 17, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Requests_are_a_closed_list()
    {
        Assert.Equal(new[] { "free 1", "free 2", "free 4", "free 0" }, LimitBreak.Hours.Append(0).Select(LimitBreak.Request));
        Assert.Throws<ArgumentOutOfRangeException>(() => LimitBreak.Request(3));
        Assert.Contains("if ($r -cin 'free 1', 'free 2', 'free 4') { $h = [int]$r.Substring(5)\r\n", LimitBreak.GetAgentLines());
        Assert.Contains("if ($r -ceq 'free 0') { ", LimitBreak.GetAgentLines());
        var back = "$c = '" + AgentCommands.EscapeSingleQuoted(LimitBreak.GetRestore()) + "'\r\n";
        Assert.StartsWith(back, LimitBreak.GetAgentLines());
        Assert.StartsWith("try { " + back + "$h = 4\r\n$q = ", LimitBreak.GetElevatedScript(4));
        Assert.StartsWith("try { " + back + "if (Get-ScheduledTask -TaskName 'BackblazeMonitorBreak' ", LimitBreak.GetElevatedScript(0));
    }

    [Fact]
    public void The_way_back_is_set_before_the_limit_is_lifted()
    {
        var body = LimitBreak.GetBody();
        int P(string s) => body.IndexOf(s, StringComparison.Ordinal);
        Assert.InRange(P("Register-ScheduledTask -TaskName 'BackblazeMonitorBreak'"), 1, P("Disable-ScheduledTask") - 1);
        Assert.InRange(P("Disable-ScheduledTask"), 1, P("Remove-NetQosPolicy") - 1);
        // also at the start of a computer that was off, where it does nothing before the end
        Assert.Contains("(New-ScheduledTaskTrigger -AtStartup), (New-ScheduledTaskTrigger -AtLogOn) -Action", body);
        Assert.Contains("\"if ([DateTime]::UtcNow.Ticks -lt $u) { exit 0 }`r`n\" + $c", body);
        Assert.EndsWith("Unregister-ScheduledTask -TaskName 'BackblazeMonitorBreak' -Confirm:$false -ErrorAction Stop", LimitBreak.GetRestore());
    }

    [Fact]
    public void The_installation_fits_in_a_Windows_command_line()
    {
        var bits = QosChoices.AgentBits(QosChoices.All).ToList();
        var setup = AgentCommands.GetSetup(@"C:\ProgramData\BackblazeMonitor\S-1-5-21-1234567890-1234567890-1234567890-1001\requete.txt", bits, "S-1-5-21-1234567890-1234567890-1234567890-1001");
        Assert.InRange(EncodedCommand.Encode(setup + LimitBreak.GetElevatedScript(4)).Length, 1, 32000);
    }

    [Theory]
    [InlineData(120, "2 h 00 left", true)]
    [InlineData(119.5, "2 h 00 left", true)]
    [InlineData(61, "1 h 01 left", true)]
    [InlineData(59.2, "1 h 00 left", true)]
    [InlineData(12, "12 min left", true)]
    [InlineData(-0.3, "ending...", true)]
    [InlineData(-0.6, "ending...", false)]
    [InlineData(300, "5 h 00 left", false)] // no such duration: the clock was wrong
    public void Time_left(double minutes, string text, bool active)
    {
        var until = Now.AddMinutes(minutes);
        Assert.Equal(text, LimitBreak.Left(until, Now));
        Assert.Equal(active, LimitBreak.IsActive(until, Now));
        Assert.Equal(active ? "No limit: " + text : "No limit for", LimitBreak.MenuText(until, Now));
    }

    [Fact]
    public void The_message_gives_the_time_left_instead_of_the_window()
    {
        var local = new DateTime(2026, 12, 16, 12, 0, 0, DateTimeKind.Local);
        var day = Schedule.Parse("08:00-22:00=3");
        var m = new LimitMessageState();
        Assert.True(m.Tick(day, local, 0, local.ToUniversalTime().AddMinutes(90)));
        Assert.Equal(("1 h 30 left", MessageTone.Neutral), (m.Text, m.Tone)); // no limit inside a window: wanted
        Assert.True(m.Tick(day, local, 0));
        Assert.Equal(LimitMessages.WindowNotActive, m.Text);
    }

    [Fact]
    public void The_end_is_kept_in_the_settings()
    {
        var s = new Settings { FreeUntil = Now, FreeBack = 5_000_000 };
        Assert.Equal(5_000_000, Settings.Parse(s.ToFileText()).FreeBack);
        Assert.Contains("FreeUntil=2026-12-16T17:00:00Z\r\n", s.ToFileText());
        var back = Settings.Parse(s.ToFileText()).FreeUntil;
        Assert.Equal((Now, DateTimeKind.Utc), (back, back!.Value.Kind));
        Assert.DoesNotContain("FreeUntil", new Settings().ToFileText());
        Assert.Null(Settings.Parse("FreeUntil=tomorrow").FreeUntil);

        var path = Path.GetTempFileName();
        try
        {
            s.Save(path);
            s.FreeUntil = null;
            s.Save(path);
            Assert.DoesNotContain("Free", File.ReadAllText(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Notices()
    {
        Assert.Null(LimitBreak.GetNotice(2, ActionOutcome.Done));
        Assert.Equal(new ActionNotice("No limit failed", "The limit was not changed.", true), LimitBreak.GetNotice(2, ActionOutcome.Failed));
        Assert.Equal("Limit back cancelled", LimitBreak.GetNotice(0, ActionOutcome.Cancelled)!.Title);
    }
}

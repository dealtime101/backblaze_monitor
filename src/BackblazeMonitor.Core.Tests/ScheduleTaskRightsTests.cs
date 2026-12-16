using Xunit;

namespace BackblazeMonitor.Core.Tests;

public class ScheduleTaskRightsTests
{
    private static string Setup(string sid) => ScheduleCommands.GetSetup(Schedule.Parse("08:00-22:00=3")!, new DateTime(2026, 12, 16), sid: sid);

    [Fact]
    public void The_user_may_read_the_window_task_and_nothing_more()
    {
        var setup = Setup("S-1-5-21-1-2-3-1001");
        Assert.Contains(
            "| Out-Null\r\ntry { $c = New-Object -ComObject Schedule.Service; $c.Connect(); $c.GetFolder('\\').GetTask('BackblazeMonitorSchedule')" +
            ".SetSecurityDescriptor('D:(A;;FA;;;SY)(A;;FA;;;BA)(A;;GR;;;S-1-5-21-1-2-3-1001)', 0) } catch { }\r\n" + LimitBreak.Forget + "\r\nfunction Test-InSchedule", setup);
    }

    [Theory]
    [InlineData("")]
    [InlineData("S-1-5-21');Remove-Item C:\\;('")]
    public void No_right_without_a_real_sid(string sid) => Assert.DoesNotContain("SetSecurityDescriptor", Setup(sid));
}

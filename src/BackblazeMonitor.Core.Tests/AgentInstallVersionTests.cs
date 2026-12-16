using BackblazeMonitor.Core;
using Xunit;

namespace BackblazeMonitor.Core.Tests;

public sealed class AgentInstallVersionTests
{
    [Fact]
    public void The_installation_number_is_part_of_what_is_compared()
    {
        var bits = new[] { 1000000L };
        Assert.StartsWith($"# install {AgentCommands.InstallVersion}\r\n", AgentCommands.GetCommand(@"C:\x\r.txt", bits));
        var old = "-NoLogo -NoProfile -NonInteractive -EncodedCommand " + EncodedCommand.Encode(AgentCommands.GetCommand(@"C:\x\r.txt", bits).Replace($"# install {AgentCommands.InstallVersion}\r\n", ""));
        Assert.False(AgentCommands.IsCurrent(old, @"C:\x\r.txt", bits));
    }
}

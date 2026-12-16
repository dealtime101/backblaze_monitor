using BackblazeMonitor.Core;
using Xunit;

namespace BackblazeMonitor.Core.Tests;

public sealed class PowerShellErrorTests
{
    [Theory]
    [InlineData("  plain text \r\n", "plain text")]
    [InlineData("#< CLIXML\r\n<Objs><Obj S=\"progress\"><AV>Preparing</AV></Obj><S S=\"Error\">boom &lt;x&gt;_x000D__x000A_</S><S S=\"Error\">  + line two</S></Objs>", "boom <x>\r\n  + line two")]
    public void Stderr_is_readable(string stderr, string expected) => Assert.Equal(expected, PowerShellError.Text(stderr));
}

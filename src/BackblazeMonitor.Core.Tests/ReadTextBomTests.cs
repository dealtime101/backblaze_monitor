using BackblazeMonitor.Core;
using Xunit;

namespace BackblazeMonitor.Core.Tests;

public sealed class ReadTextBomTests
{
    [Fact]
    public void The_byte_order_mark_is_not_part_of_the_text()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "<a/>", new System.Text.UTF8Encoding(true));
            Assert.Equal("<a/>", SharedFile.ReadText(path));
        }
        finally
        {
            File.Delete(path);
        }
    }
}

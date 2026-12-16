using BackblazeMonitor.Core;
using Xunit;

namespace BackblazeMonitor.Core.Tests;

public sealed class FileRotationFailureTests
{
    [Fact]
    public void A_move_that_fails_returns_false()
    {
        var dir = Directory.CreateTempSubdirectory("bbm-rotate").FullName;
        try
        {
            var path = Path.Combine(dir, "error.log");
            File.WriteAllText(path, "0123456789");
            Directory.CreateDirectory(Path.Combine(path + ".old", "taken"));
            Assert.False(FileRotation.RotateIfLarger(path, maxBytes: 1));
            Assert.True(File.Exists(path));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}

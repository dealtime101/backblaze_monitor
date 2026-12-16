using BackblazeMonitor.Core;
using Xunit;

namespace BackblazeMonitor.Core.Tests;

public sealed class ReadFailuresListenerTests
{
    [Fact]
    public void A_listener_that_throws_does_not_silence_the_next_one()
    {
        var mine = Directory.CreateTempSubdirectory("bbm-listener").FullName; // a folder read as a file fails
        var heard = false;
        void Bad(string p, Exception e) { if (p == mine) throw new InvalidOperationException(); }
        void Good(string p, Exception e) { if (p == mine) heard = true; }
        ReadFailures.Reported += Bad;
        ReadFailures.Reported += Good;
        try
        {
            Assert.Null(SharedFile.ReadText(mine));
            Assert.True(heard);
        }
        finally
        {
            ReadFailures.Reported -= Bad;
            ReadFailures.Reported -= Good;
            Directory.Delete(mine);
        }
    }
}

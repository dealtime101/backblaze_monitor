using System.Net;
using Xunit;

namespace BackblazeMonitor.Core.Tests;

public class UpdateCheckTests
{
    private static readonly DateTime Now = new(2026, 12, 16, 17, 0, 0, DateTimeKind.Utc);

    private sealed class Fake(Func<HttpResponseMessage> answer) : HttpMessageHandler
    {
        public HttpRequestMessage? Got;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Got = request;
            return Task.FromResult(answer());
        }
    }

    private static Fake Json(string body) => new(() => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });

    [Fact]
    public async Task Reads_the_tag_and_says_nothing_of_the_computer()
    {
        var net = Json("{\"tag_name\":\"v1.4\",\"html_url\":\"https://example.org/x\"}");
        Assert.Equal(("1.4", null), await UpdateCheck.GetLatestAsync(net));
        Assert.Equal("https://api.github.com/repos/dealtime101/backblaze_monitor/releases/latest", net.Got!.RequestUri!.ToString());
        Assert.Equal("BackblazeMonitor", Assert.Single(net.Got.Headers).Value.Single());
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("<html>")]
    [InlineData("{\"tag_name\":7}")]
    [InlineData("{\"tag_name\":\"v1.4 run this\"}")]
    [InlineData("{\"tag_name\":\"v1.4\\n\"}")]
    public async Task Any_other_answer_is_not_a_version(string body) =>
        Assert.Equal((null, "The answer of GitHub was not understood."), await UpdateCheck.GetLatestAsync(Json(body)));

    [Fact]
    public async Task No_answer_is_said()
    {
        Assert.Equal((null, "GitHub answered HTTP 403."), await UpdateCheck.GetLatestAsync(new Fake(() => new HttpResponseMessage(HttpStatusCode.Forbidden))));
        Assert.Equal((null, "no network"), await UpdateCheck.GetLatestAsync(new Fake(() => throw new HttpRequestException("no network"))));
        Assert.Equal((null, "GitHub did not answer in 15 seconds."), await UpdateCheck.GetLatestAsync(new Fake(() => throw new TaskCanceledException())));
    }

    [Theory]
    [InlineData("1.4", "1.3", true)]
    [InlineData("1.10", "1.9", true)]
    [InlineData("2.0", "1.9", true)]
    [InlineData("1.3.1", "1.3", true)]
    [InlineData("1.3.0", "1.3", false)]
    [InlineData("1.3", "1.3", false)]
    [InlineData("1.2", "1.3", false)]
    [InlineData("new", "1.3", false)]
    [InlineData(null, "1.3", false)]
    public void Newer(string? latest, string mine, bool newer) => Assert.Equal(newer, UpdateCheck.IsNewer(latest, mine));

    [Fact]
    public void Once_a_week()
    {
        Assert.True(UpdateCheck.IsDue(null, Now));
        Assert.True(UpdateCheck.IsDue(Now.AddDays(-7), Now));
        Assert.False(UpdateCheck.IsDue(Now.AddDays(-6.9), Now));
        Assert.True(UpdateCheck.IsDue(Now.AddDays(30), Now)); // the clock was wrong
    }

    [Fact]
    public void Off_unless_chosen()
    {
        Assert.False(new Settings().UpdateWeekly);
        Assert.DoesNotContain("Update", new Settings { UpdateChecked = Now }.ToFileText());
        Assert.False(Settings.Parse("UpdateCheck=weeklyish").UpdateWeekly);
        Assert.False(Settings.Parse("UpdateChecked=2026-12-16T17:00:00Z").UpdateWeekly);

        var text = new Settings { UpdateWeekly = true, UpdateChecked = Now }.ToFileText();
        Assert.Contains("UpdateCheck=weekly\r\nUpdateChecked=2026-12-16T17:00:00Z\r\n", text);
        var back = Settings.Parse(text);
        Assert.Equal((true, Now), (back.UpdateWeekly, back.UpdateChecked));

        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, text);
            back.UpdateWeekly = false;
            back.Save(path);
            Assert.DoesNotContain("Update", File.ReadAllText(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Menu_text()
    {
        Assert.Equal("Updates", UpdateCheck.MenuText(null));
        Assert.Equal("Updates: version 1.4 available", UpdateCheck.MenuText("1.4"));
    }
}

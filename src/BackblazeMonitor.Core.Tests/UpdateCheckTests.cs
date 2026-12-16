using System.Net;
using Xunit;

namespace BackblazeMonitor.Core.Tests;

public class UpdateCheckTests
{
    private static readonly DateTime Now = new(2026, 12, 16, 17, 0, 0, DateTimeKind.Utc);

    private sealed class Fake(Func<HttpResponseMessage> gitHub, Func<HttpResponseMessage> site) : HttpMessageHandler
    {
        public readonly List<HttpRequestMessage> Got = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Got.Add(request);
            return Task.FromResult(request.RequestUri!.Host == "api.github.com" ? gitHub() : site());
        }
    }

    private static Func<HttpResponseMessage> Body(string body) => () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };

    private static Func<HttpResponseMessage> Hub(string tag) => Body("{\"tag_name\":\"" + tag + "\",\"html_url\":\"https://example.org/x\"}");

    private static Func<HttpResponseMessage> Site(string version) =>
        Body($"<a href=\"/downloads/PingTool-9.9.9-e709f3b-win-x64.zip\"></a><a href=\"/downloads/BackblazeMonitor-{version}-01ec7d6-win-x64.zip\" download>");

    [Theory]
    [InlineData("v1.4", "1.3.0", "1.4", UpdateCheck.GitHubPage)]
    [InlineData("v1.2", "1.3.0", "1.3", UpdateCheck.SitePage)]
    [InlineData("v1.4", "1.4.0", "1.4", UpdateCheck.GitHubPage)]
    [InlineData("v1.4", "1.4.1", "1.4.1", UpdateCheck.SitePage)]
    public async Task The_highest_of_the_two_sites(string hub, string site, string latest, string page) =>
        Assert.Equal(new UpdateResult(latest, page, ""), await UpdateCheck.GetLatestAsync(new Fake(Hub(hub), Site(site))));

    [Fact]
    public async Task The_requests_say_nothing_of_the_computer()
    {
        var net = new Fake(Hub("v1.4"), Site("1.4.0"));
        await UpdateCheck.GetLatestAsync(net);
        Assert.Equal(
            new[] { "https://api.github.com/repos/dealtime101/backblaze_monitor/releases/latest", UpdateCheck.SitePage },
            net.Got.Select(r => r.RequestUri!.ToString()));
        Assert.All(net.Got, r => Assert.Equal("BackblazeMonitor", Assert.Single(r.Headers).Value.Single()));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("<html>")]
    [InlineData("{\"tag_name\":7}")]
    [InlineData("{\"tag_name\":\"v1.4 run this\"}")]
    [InlineData("{\"tag_name\":\"v1.4\\n\"}")]
    public async Task Any_other_answer_is_not_a_version(string body)
    {
        Assert.Equal(
            new UpdateResult(null, UpdateCheck.GitHubPage, "The answer of GitHub was not understood.\nThe answer of dealtimeworlds.com was not understood."),
            await UpdateCheck.GetLatestAsync(new Fake(Body(body), Body(body))));
        Assert.Null((await UpdateCheck.GetLatestAsync(new Fake(Body(body), Site("1..4")))).Latest);
    }

    [Fact]
    public async Task One_site_is_enough_and_the_other_is_named()
    {
        Func<HttpResponseMessage> refused = () => new HttpResponseMessage(HttpStatusCode.Forbidden);
        var site = await UpdateCheck.GetLatestAsync(new Fake(refused, Site("1.4.0")));
        Assert.Equal(new UpdateResult("1.4", UpdateCheck.SitePage, "GitHub answered HTTP 403."), site);
        Assert.EndsWith("Only one of the two sites answered: GitHub answered HTTP 403.", UpdateCheck.GetUpToDate(site));

        var hub = await UpdateCheck.GetLatestAsync(new Fake(Hub("v1.4"), () => throw new TaskCanceledException()));
        Assert.Equal(new UpdateResult("1.4", UpdateCheck.GitHubPage, "dealtimeworlds.com did not answer in 15 seconds."), hub);

        Func<HttpResponseMessage> down = () => throw new HttpRequestException("no network");
        Assert.Equal(new UpdateResult(null, UpdateCheck.GitHubPage, "GitHub: no network\ndealtimeworlds.com: no network"), await UpdateCheck.GetLatestAsync(new Fake(down, down)));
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
        Assert.Equal("Updates", UpdateCheck.MenuText(null, false, Now));
        Assert.Equal("Updates: version 1.4 available", UpdateCheck.MenuText("1.4", true, Now));
        Assert.Equal("Updates: no answer since Dec 16", UpdateCheck.MenuText(null, true, Now));
        Assert.Equal("Updates: no answer yet", UpdateCheck.MenuText(null, true, null));
    }

    [Fact]
    public void A_month_without_an_answer()
    {
        Assert.True(UpdateCheck.IsSilent(Now.AddDays(-30), Now));
        Assert.False(UpdateCheck.IsSilent(Now.AddDays(-29), Now));
        Assert.False(UpdateCheck.IsSilent(null, Now));
    }
}

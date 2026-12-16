using System.Net;
using System.Text.Json;
using Xunit;

namespace BackblazeMonitor.Core.Tests;

public class AlertPushTests
{
    private static readonly DateTime Now = new(2026, 12, 16, 14, 5, 0);

    private sealed class Fake : HttpMessageHandler
    {
        public Func<HttpStatusCode> Answer = () => HttpStatusCode.OK;
        public readonly List<(string Type, string Body)> Got = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Got.Add((request.Content!.Headers.ContentType!.MediaType!, await request.Content.ReadAsStringAsync(token)));
            return new HttpResponseMessage(Answer());
        }
    }

    [Fact]
    public async Task Plain_text_with_the_machine_and_the_time_and_only_once()
    {
        var net = new Fake();
        using var push = new AlertPush("https://ntfy.sh/topic", "plex", net);
        push.Add(Alerts.StopTitle, Alerts.StopMessage, Now);
        Assert.Null(await push.FlushAsync(Now));
        Assert.Null(await push.FlushAsync(Now));
        Assert.Equal(("text/plain", "Backblaze stopped - plex, Dec 16, 14:05\n" + Alerts.StopMessage), Assert.Single(net.Got));
    }

    [Theory]
    [InlineData("https://discord.com/api/webhooks/1/x", "content")]
    [InlineData("https://hooks.slack.com/services/x", "text")]
    public async Task Discord_and_Slack_get_their_json(string url, string field)
    {
        var net = new Fake();
        using var push = new AlertPush(url, "plex", net);
        Assert.Null(await push.TestAsync(Now));
        var (type, body) = Assert.Single(net.Got);
        Assert.Equal("application/json", type);
        Assert.StartsWith("Test - plex", JsonDocument.Parse(body).RootElement.GetProperty(field).GetString());
    }

    [Fact]
    public async Task No_network_keeps_the_messages_in_order_and_tries_again_after_5_minutes()
    {
        var net = new Fake { Answer = () => throw new HttpRequestException("no route") };
        using var push = new AlertPush("https://ntfy.sh/topic", "plex", net);
        push.Add("one", "", Now);
        push.Add("two", "", Now);
        Assert.NotNull(await push.FlushAsync(Now));
        Assert.Equal(2, push.Waiting);

        net.Got.Clear();
        net.Answer = () => HttpStatusCode.OK;
        Assert.Null(await push.FlushAsync(Now.AddMinutes(4)));
        Assert.Empty(net.Got);
        Assert.Null(await push.FlushAsync(Now.AddMinutes(5)));
        Assert.Equal(new[] { "one", "two" }, net.Got.Select(g => g.Body[..3]));
        Assert.Equal(0, push.Waiting);
    }

    [Theory]
    [InlineData(503, 1)]
    [InlineData(429, 1)]
    [InlineData(404, 0)]
    [InlineData(302, 0)]
    public async Task A_refusal_is_dropped_and_a_passing_failure_is_kept(int code, int waiting)
    {
        using var push = new AlertPush("https://ntfy.sh/secret", "plex", new Fake { Answer = () => (HttpStatusCode)code });
        push.Add("one", "", Now);
        var error = await push.FlushAsync(Now);
        Assert.Contains(code.ToString(), error!.Message);
        Assert.DoesNotContain("secret", error.ToString());
        Assert.Equal(waiting, push.Waiting);
    }

    [Fact]
    public async Task Off_when_empty_and_an_error_when_it_is_not_a_web_address()
    {
        var net = new Fake();
        using var off = new AlertPush("", "plex", net);
        Assert.False(off.Enabled);
        off.Add("one", "", Now);
        Assert.Equal(0, off.Waiting);

        foreach (var url in new[] { "ntfy.sh/topic", "file:///c:/x" })
        {
            using var bad = new AlertPush(url, "plex", net);
            Assert.True(bad.Enabled);
            Assert.Equal(AlertPush.BadUrl, await bad.TestAsync(Now));
        }

        Assert.Empty(net.Got);
    }

    [Fact]
    public void The_queue_is_bounded()
    {
        using var push = new AlertPush("https://ntfy.sh/topic", "plex", new Fake());
        for (var i = 0; i < 50; i++) push.Add("x", "", Now);
        Assert.Equal(AlertPush.MaxWaiting, push.Waiting);
    }

    [Fact]
    public void Each_alert_gives_one_recovery()
    {
        var none = new CompleteBackup("unused");
        var t = new AlertTracker { StallMin = 120 };
        t.OnServiceStatus("Running", Now);
        Assert.Empty(t.TakeRecoveries(null, 50, none)); // nothing was announced

        Assert.NotNull(t.OnServiceStatus("Stopped", Now.AddHours(1)));
        Assert.Empty(t.TakeRecoveries(null, 50, none));
        t.OnServiceStatus("Running", Now.AddHours(2));
        Assert.Equal("The service is running again.", Assert.Single(t.TakeRecoveries(null, 50, none)));
        Assert.Empty(t.TakeRecoveries(null, 50, none));

        Assert.NotNull(t.CheckStall(null, 50, "continuously", Now.AddHours(5)));
        Assert.Empty(t.TakeRecoveries(Now, 50, none)); // a send older than the silence is not an end
        Assert.Equal("Files are being sent again.", Assert.Single(t.TakeRecoveries(Now.AddHours(6), 50, none)));
        Assert.Empty(t.TakeRecoveries(Now.AddHours(6), 0, none));
    }

    [Fact]
    public void A_complete_backup_ends_its_alert()
    {
        var dir = Directory.CreateTempSubdirectory("bbm-push").FullName;
        try
        {
            var utc = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
            var b = new CompleteBackup(Path.Combine(dir, "complete.txt"));
            var t = new AlertTracker();
            b.Note(10, utc, utc);
            Assert.NotNull(t.CheckComplete(b, utc.AddDays(7)));
            Assert.Empty(t.TakeRecoveries(null, 50, b));
            b.Note(0, utc.AddDays(8), utc.AddDays(8));
            Assert.Equal("The backup is complete.", Assert.Single(t.TakeRecoveries(null, 0, b)));
            Assert.Empty(t.TakeRecoveries(null, 0, b));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void The_address_typed_by_hand_survives_a_save()
    {
        var dir = Directory.CreateTempSubdirectory("bbm-push").FullName;
        try
        {
            var path = Path.Combine(dir, "settings.txt");
            var s = Settings.Load(path);
            Assert.Equal("", s.AlertUrl);
            Assert.DoesNotContain("AlertUrl", s.ToFileText());
            File.WriteAllText(path, "AlertUrl = https://ntfy.sh/a?b=c \r\n");
            Assert.True(s.Save(path));
            Assert.True(s.Save(path));
            Assert.Equal("https://ntfy.sh/a?b=c", Settings.Load(path).AlertUrl);
            Assert.Single(File.ReadAllLines(path), l => l.Contains("AlertUrl"));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}

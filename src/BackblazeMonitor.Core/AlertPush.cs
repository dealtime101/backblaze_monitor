using System.Net;
using System.Text;
using System.Text.Json;

namespace BackblazeMonitor.Core;

/// <summary>
/// Sends the alerts to the address of <c>AlertUrl</c> (ntfy, Discord, Slack, or any webhook that takes a POST).
/// A message that could not leave waits here and is tried again: the outage that raises the alert is often the
/// one that stops it from going out. One thread uses it (the UI thread). The address is a secret (whoever has it
/// can post, or read): it never appears in an error.
/// </summary>
public sealed class AlertPush : IDisposable
{
    public const string BadUrl = "AlertUrl in settings.txt is not an http:// or https:// address.";
    /// <summary>Messages kept while the address does not answer; the oldest goes first.</summary>
    public const int MaxWaiting = 20;
    private static readonly TimeSpan RetryEvery = TimeSpan.FromMinutes(5);

    private readonly HttpClient _http;
    private readonly Uri? _url;
    private readonly string _machine;
    private readonly Queue<string> _waiting = new();
    private DateTime _notBefore = DateTime.MinValue;
    private bool _sending;

    /// <param name="url">Value of AlertUrl; empty = the feature is off.</param>
    /// <param name="machine">Name that says which computer is talking.</param>
    /// <param name="handler">Transport, for the tests.</param>
    public AlertPush(string url, string machine, HttpMessageHandler? handler = null)
    {
        Enabled = url.Length > 0;
        _url = Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "http" or "https" ? u : null;
        _machine = machine;
        // A redirected POST turns into a GET: better an error that says so than an alert that never shows
        _http = new HttpClient(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(15) };
    }

    /// <summary>Whether AlertUrl holds something, valid or not.</summary>
    public bool Enabled { get; }

    /// <summary>Messages not sent yet.</summary>
    public int Waiting => _waiting.Count;

    /// <summary>Puts a message in the queue. It carries its own time, since it may leave later.</summary>
    public void Add(string title, string message, DateTime now)
    {
        if (!Enabled) return;
        if (_waiting.Count >= MaxWaiting) _waiting.Dequeue();
        _waiting.Enqueue(Text(title, message, now));
    }

    /// <summary>
    /// Sends what waits, oldest first. Returns the error to log, or <c>null</c>. No answer, a 5xx, 408 or 429 keeps
    /// the message for 5 minutes later; any other refusal drops it, since it would be refused again.
    /// </summary>
    public async Task<Exception?> FlushAsync(DateTime nowUtc)
    {
        if (_sending || _waiting.Count == 0 || nowUtc < _notBefore) return null;
        _sending = true;
        try
        {
            Exception? refused = null;
            while (_waiting.TryPeek(out var text))
            {
                var (error, retry) = await PostAsync(text);
                if (error is not null && retry)
                {
                    _notBefore = nowUtc + RetryEvery;
                    return error;
                }

                refused ??= error;
                // Add may have dropped the oldest one meanwhile: only the message just handled goes
                if (_waiting.TryPeek(out var head) && ReferenceEquals(head, text)) _waiting.Dequeue();
            }

            return refused;
        }
        finally
        {
            _sending = false;
        }
    }

    /// <summary>Sends a test message now, outside the queue. Returns what went wrong, or <c>null</c>.</summary>
    public async Task<string?> TestAsync(DateTime now) =>
        (await PostAsync(Text("Test", "Alerts from Backblaze Monitor will arrive here.", now))).Error?.Message;

    private string Text(string title, string message, DateTime now) =>
        $"{title} - {_machine}, {now.ToString("MMM d, HH':'mm", BzConstants.English)}\n{message}";

    private async Task<(Exception? Error, bool Retry)> PostAsync(string text)
    {
        if (_url is null) return (new InvalidOperationException(BadUrl), false);
        try
        {
            using var content = Body(_url, text);
            using var answer = await _http.PostAsync(_url, content);
            if (answer.IsSuccessStatusCode) return (null, false);
            var code = (int)answer.StatusCode;
            return (new HttpRequestException($"The alert address answered HTTP {code}."),
                code >= 500 || answer.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests);
        }
        catch (OperationCanceledException)
        {
            return (new TimeoutException("The alert address did not answer in 15 seconds."), true);
        }
        catch (Exception ex)
        {
            return (ex, true);
        }
    }

    // Discord and Slack only take JSON, each with its own field; everything else gets the plain text ntfy shows as is
    private static StringContent Body(Uri url, string text)
    {
        var field = url.Host.ToLowerInvariant() switch
        {
            "discord.com" or "discordapp.com" => "content",
            "hooks.slack.com" => "text",
            _ => null,
        };
        return field is null
            ? new StringContent(text, Encoding.UTF8, "text/plain")
            : new StringContent(JsonSerializer.Serialize(new Dictionary<string, string> { [field] = text }), Encoding.UTF8, "application/json");
    }

    public void Dispose() => _http.Dispose();
}

using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BackblazeMonitor.Core;

/// <summary>
/// Compares this version with the last one published on GitHub. It only says so and opens the page: nothing is
/// downloaded, nothing is replaced. The request carries nothing about the computer, not even the version in use.
/// </summary>
public static class UpdateCheck
{
    /// <summary>Page opened for the download. Fixed here: never an address taken from the answer.</summary>
    public const string Page = "https://github.com/dealtime101/backblaze_monitor/releases/latest";
    private const string Api = "https://api.github.com/repos/dealtime101/backblaze_monitor/releases/latest";

    private static readonly TimeSpan Every = TimeSpan.FromDays(7);
    private static readonly Regex Tag = new(@"\Av?([0-9]{1,5})\.([0-9]{1,5})(?:\.([0-9]{1,5}))?\z", RegexOptions.CultureInvariant);

    /// <summary>Last published version, or what went wrong, in words for the user.</summary>
    /// <param name="handler">Transport, for the tests.</param>
    public static async Task<(string? Latest, string? Error)> GetLatestAsync(HttpMessageHandler? handler = null)
    {
        try
        {
            using var http = new HttpClient(handler ?? new SocketsHttpHandler()) { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 1 << 20 };
            using var ask = new HttpRequestMessage(HttpMethod.Get, Api);
            ask.Headers.UserAgent.ParseAdd("BackblazeMonitor"); // GitHub refuses a request without one
            using var answer = await http.SendAsync(ask);
            if (!answer.IsSuccessStatusCode) return (null, $"GitHub answered HTTP {(int)answer.StatusCode}.");
            using var json = JsonDocument.Parse(await answer.Content.ReadAsStringAsync());
            return json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("tag_name", out var tag) &&
                   tag.ValueKind == JsonValueKind.String && Parse(tag.GetString()) is not null
                ? (tag.GetString()!.TrimStart('v'), null)
                : (null, "The answer of GitHub was not understood.");
        }
        catch (OperationCanceledException)
        {
            return (null, "GitHub did not answer in 15 seconds.");
        }
        catch (JsonException)
        {
            return (null, "The answer of GitHub was not understood.");
        }
        catch (Exception ex)
        {
            return (null, ex.Message);
        }
    }

    /// <summary>"v1.3" and "1.3.0" are the same version; anything else than two or three numbers is <c>null</c>.</summary>
    private static Version? Parse(string? tag)
    {
        var m = Tag.Match(tag ?? "");
        int N(int i) => m.Groups[i].Success ? int.Parse(m.Groups[i].Value, CultureInfo.InvariantCulture) : 0;
        return m.Success ? new Version(N(1), N(2), N(3)) : null;
    }

    /// <summary>Whether <paramref name="latest"/> is above <paramref name="mine"/>.</summary>
    public static bool IsNewer(string? latest, string mine) => Parse(latest) is { } l && Parse(mine) is { } m && l > m;

    /// <summary>Whether the weekly check is due. A date in the future (a clock that was wrong) counts for nothing.</summary>
    public static bool IsDue(DateTime? lastUtc, DateTime nowUtc) => lastUtc is not { } last || last > nowUtc || nowUtc - last >= Every;

    /// <summary>Text of the menu entry.</summary>
    public static string MenuText(string? newer) => newer is null ? "Updates" : $"Updates: version {newer} available";

    /// <summary>What the box says when a newer version is out.</summary>
    public static string GetAsk(string latest) =>
        $"Version {latest} is available, this one is {AppInfo.Version}.\n\nOpen the download page? Nothing is downloaded or replaced by the tile.";

    /// <summary>What the box says otherwise.</summary>
    public static string GetUpToDate(string latest) => $"No newer version. This one is {AppInfo.Version}, the last one published is {latest}.";
}

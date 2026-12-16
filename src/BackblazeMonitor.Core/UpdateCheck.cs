using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BackblazeMonitor.Core;

/// <summary>What a check found.</summary>
/// <param name="Latest">Highest version published; <c>null</c> = no site answered.</param>
/// <param name="Page">Where to download it.</param>
/// <param name="Errors">Sites that did not answer, in words for the user; empty = both did.</param>
public sealed record UpdateResult(string? Latest, string Page, string Errors);

/// <summary>
/// Compares this version with the last one published on GitHub and on dealtimeworlds.com, which do not always get it
/// together. It only says so and opens the page: nothing is downloaded, nothing is replaced. The requests carry
/// nothing about the computer, not even the version in use.
/// </summary>
public static class UpdateCheck
{
    /// <summary>Pages opened for the download. Fixed here: never an address taken from an answer.</summary>
    public const string GitHubPage = "https://github.com/dealtime101/backblaze_monitor/releases/latest";
    public const string SitePage = "https://dealtimeworlds.com/en/products/backblaze-monitor/";
    private const string Api = "https://api.github.com/repos/dealtime101/backblaze_monitor/releases/latest";

    private static readonly TimeSpan Every = TimeSpan.FromDays(7);
    private static readonly TimeSpan Silent = TimeSpan.FromDays(30);
    private static readonly Regex Tag = new(@"\Av?([0-9]{1,5})\.([0-9]{1,5})(?:\.([0-9]{1,5}))?\z", RegexOptions.CultureInvariant);
    private static readonly Regex Zip = new(@"/BackblazeMonitor-([0-9.]{3,17})-[0-9a-f]+-win-x64\.zip", RegexOptions.CultureInvariant);

    /// <summary>Asks both sites and keeps the highest version; GitHub when they have the same.</summary>
    /// <param name="handler">Transport, for the tests.</param>
    public static async Task<UpdateResult> GetLatestAsync(HttpMessageHandler? handler = null)
    {
        using var http = new HttpClient(handler ?? new SocketsHttpHandler()) { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 2 << 20 };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("BackblazeMonitor"); // GitHub refuses a request without one
        var asks = new[] { AskAsync(http, "GitHub", Api, FromGitHub), AskAsync(http, "dealtimeworlds.com", SitePage, FromSite) };
        var (hub, site) = (await asks[0], await asks[1]);
        var useSite = hub.Found is null ? site.Found is not null : site.Found is not null && IsNewer(site.Found, hub.Found);
        return new UpdateResult(
            useSite ? site.Found : hub.Found,
            useSite ? SitePage : GitHubPage,
            string.Join("\n", new[] { hub.Error, site.Error }.Where(e => e is not null)));
    }

    private static async Task<(string? Found, string? Error)> AskAsync(HttpClient http, string name, string url, Func<string, string?> read)
    {
        try
        {
            using var answer = await http.GetAsync(url);
            if (!answer.IsSuccessStatusCode) return (null, $"{name} answered HTTP {(int)answer.StatusCode}.");
            return read(await answer.Content.ReadAsStringAsync()) is { } found ? (found, null) : (null, $"The answer of {name} was not understood.");
        }
        catch (OperationCanceledException)
        {
            return (null, $"{name} did not answer in 15 seconds.");
        }
        catch (JsonException)
        {
            return (null, $"The answer of {name} was not understood.");
        }
        catch (Exception ex)
        {
            return (null, $"{name}: {ex.Message}");
        }
    }

    private static string? FromGitHub(string body)
    {
        using var json = JsonDocument.Parse(body);
        return json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("tag_name", out var tag) && tag.ValueKind == JsonValueKind.String
            ? Text(tag.GetString())
            : null;
    }

    // The name of the zip on the product page carries its version
    private static string? FromSite(string body) =>
        Zip.Matches(body).Select(m => Text(m.Groups[1].Value)).Where(v => v is not null).MaxBy(Parse);

    /// <summary>The version as the tile writes its own: "1.4" for "v1.4" and "1.4.0"; <c>null</c> = not a version.</summary>
    private static string? Text(string? tag) => Parse(tag) is { } v ? v.ToString(v.Build > 0 ? 3 : 2) : null;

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

    /// <summary>Whether the weekly check has had no answer for so long that it has to be said in a balloon.</summary>
    public static bool IsSilent(DateTime? lastUtc, DateTime nowUtc) => lastUtc is { } last && nowUtc - last >= Silent;

    /// <summary>Text of the menu entry.</summary>
    /// <param name="failed">The last check had no answer.</param>
    /// <param name="lastUtc">Last one that had.</param>
    public static string MenuText(string? newer, bool failed, DateTime? lastUtc) =>
        newer is not null ? $"Updates: version {newer} available"
            : !failed ? "Updates"
            : lastUtc is { } last ? "Updates: no answer since " + last.ToLocalTime().ToString("MMM d", BzConstants.English)
            : "Updates: no answer yet";

    /// <summary>What the box says when a newer version is out.</summary>
    public static string GetAsk(string latest) =>
        $"Version {latest} is available, this one is {AppInfo.Version}.\n\nOpen the download page? Nothing is downloaded or replaced by the tile.";

    /// <summary>What the box says otherwise.</summary>
    public static string GetUpToDate(UpdateResult found) =>
        $"No newer version. This one is {AppInfo.Version}, the last one published is {found.Latest}." + (found.Errors.Length > 0 ? "\n\nOnly one of the two sites answered: " + found.Errors : "");
}

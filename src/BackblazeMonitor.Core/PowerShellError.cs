using System.Net;
using System.Text.RegularExpressions;

namespace BackblazeMonitor.Core;

/// <summary>Readable text of what Windows PowerShell wrote on stderr.</summary>
public static class PowerShellError
{
    /// <summary>
    /// With -EncodedCommand and a redirected stderr, PowerShell serializes its errors as CLIXML, -OutputFormat Text
    /// included: the error lines are taken out of the XML. Anything else comes back as it is, trimmed.
    /// </summary>
    public static string Text(string stderr)
    {
        if (!stderr.TrimStart().StartsWith("#< CLIXML", StringComparison.Ordinal)) return stderr.Trim();
        var lines = Regex.Matches(stderr, "<S S=\"Error\">([^<]*)</S>").Select(m => WebUtility.HtmlDecode(m.Groups[1].Value));
        return string.Concat(lines).Replace("_x000D_", "\r").Replace("_x000A_", "\n").Trim();
    }
}

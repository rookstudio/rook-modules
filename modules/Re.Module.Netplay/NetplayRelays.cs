using System.Globalization;

namespace Re.Module.Netplay;

/// <summary>Parses and validates custom iroh relay URLs. A relay is a public HTTPS endpoint, so a
/// custom one must be absolute, name a host, carry no credentials and stay small enough to pass on
/// a command line.</summary>
internal static class NetplayRelays
{
    internal const int MaxRelays = 4;
    internal const int MaxUrlLength = 512;
    internal const string EnvironmentVariable = "ROOK_NET_RELAY";

    private static readonly char[] Separators = [',', ';', ' ', '\t', '\r', '\n'];

    /// <summary>Splits a comma/space/semicolon separated list, trims, drops duplicates and
    /// validates every remaining URL. Null or empty text yields an empty list.</summary>
    internal static bool TryParse(
        string? text,
        out IReadOnlyList<string> relays,
        out string error)
    {
        relays = [];
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(text))
            return true;

        var parsed = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var part in text.Split(Separators, StringSplitOptions.RemoveEmptyEntries))
        {
            var url = part.Trim();
            if (url.Length == 0)
                continue;
            if (!TryValidateUrl(url, out error))
                return false;
            if (seen.Add(url))
                parsed.Add(url);
        }

        if (parsed.Count > MaxRelays)
        {
            error = $"At most {MaxRelays} netplay relay URLs are allowed.";
            return false;
        }

        relays = parsed;
        return true;
    }

    /// <summary>Validates one relay URL: absolute http/https, non-empty host, no user info, no
    /// whitespace or control characters and at most <see cref="MaxUrlLength"/> characters.</summary>
    internal static bool TryValidateUrl(string? url, out string error)
    {
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(url))
        {
            error = "A netplay relay URL is empty.";
            return false;
        }

        foreach (var character in url)
        {
            if (char.IsControl(character) || char.IsWhiteSpace(character))
            {
                error = "A netplay relay URL must not contain whitespace or control characters.";
                return false;
            }
        }

        var text = url;
        if (text.Length > MaxUrlLength)
        {
            error = $"A netplay relay URL is longer than {MaxUrlLength} characters.";
            return false;
        }

        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || string.IsNullOrEmpty(uri.Host)
            || !string.IsNullOrEmpty(uri.UserInfo))
        {
            error = $"'{Abbreviate(text)}' is not an absolute http or https relay URL with a host "
                + "and no credentials.";
            return false;
        }

        return true;
    }

    /// <summary>Builds the comparison form of a relay URL: lowercase scheme and host, default
    /// ports removed, an empty path normalized to '/', with path and query preserved. Used only
    /// for revocation matching; callers keep each document's original URL string for output.</summary>
    internal static bool TryGetCanonicalUrl(string? url, out string canonical)
    {
        canonical = string.Empty;
        if (!TryValidateUrl(url, out _)
            || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return false;
        }

        var pathAndQuery = uri.PathAndQuery;
        if (pathAndQuery.Length == 0 || pathAndQuery[0] != '/')
            pathAndQuery = "/" + pathAndQuery;
        var port = uri.IsDefaultPort
            ? string.Empty
            : ":" + uri.Port.ToString(CultureInfo.InvariantCulture);
        canonical = uri.Scheme.ToLowerInvariant()
            + "://"
            + uri.Host.ToLowerInvariant()
            + port
            + pathAndQuery;
        return true;
    }

    private static string Abbreviate(string value) =>
        value.Length <= 64 ? value : value[..64] + "...";
}

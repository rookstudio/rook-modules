using System.Net.Http;
using Re.Platform;

namespace Re.Module.Netplay;

/// <summary>One raw HTTP response from the registry directory host. The body is only trusted
/// after <see cref="NetplayRelayDirectory.TryParse"/> verifies its signature.</summary>
internal sealed record NetplayRelayHttpResponse(
    int StatusCode,
    byte[]? Body = null,
    string? Location = null);

/// <summary>The HTTP seam for a signed relay directory. Tests replace it with a local listener or
/// a stub so no public network is involved; production uses <see cref="HttpClientRelayTransport"/>.</summary>
internal interface INetplayRelayHttpTransport
{
    Task<NetplayRelayHttpResponse> SendAsync(Uri url, CancellationToken ct);
}

/// <summary>Fetches a registry-published signed <c>relays.json</c> over HTTP(S), verifies it with
/// the same parser as a local directory, and caches the verified bytes. A cached document is
/// reused only while it is within its TTL and still verifies; a tampered or expired cache refuses
/// host/join instead of falling through to invite hints.</summary>
internal sealed class NetplayRelayFetcher
{
    internal const string EnvironmentVariable = "ROOK_NET_RELAY_DIRECTORY_URL";
    internal const string CacheEnvironmentVariable = "ROOK_NET_RELAY_DIRECTORY_CACHE";
    internal const int MaxBytes = NetplayRelayDirectory.MaxFileBytes;
    internal const int MaxRedirects = 3;
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    internal static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(15);

    private readonly INetplayRelayHttpTransport _transport;

    internal NetplayRelayFetcher(INetplayRelayHttpTransport? transport = null) =>
        _transport = transport ?? new HttpClientRelayTransport();

    /// <summary>Returns the verified relays from the URL or a fresh cache. On any failure returns
    /// an error suitable for the <c>netplay.relay-directory</c> refusal; never a hint fallback.</summary>
    internal async Task<NetplayRelayFetchOutcome> LoadAsync(
        string url,
        string? keyText,
        bool allowUnsigned,
        string? cachePath,
        IPlatformEnvironment? environment,
        DateTimeOffset now,
        CancellationToken ct)
    {
        if (!NetplayRelays.TryValidateUrl(url, out var urlError))
            return NetplayRelayFetchOutcome.Failure(
                $"The configured netplay relay directory URL is invalid: {urlError}");

        var resolvedCache = ResolveCachePath(cachePath, environment);
        var fetched = await FetchAsync(new Uri(url.Trim()), ct).ConfigureAwait(false);
        if (fetched.Error is null)
        {
            if (!NetplayRelayDirectory.TryParse(
                    fetched.Body!,
                    keyText,
                    allowUnsigned,
                    now,
                    out var relays,
                    out var parseError))
            {
                return NetplayRelayFetchOutcome.Failure(parseError);
            }

            TryWriteCache(resolvedCache, fetched.Body!, now);
            return NetplayRelayFetchOutcome.Success(relays);
        }

        if (TryReadFreshCache(
                resolvedCache, keyText, allowUnsigned, now, out var cached, out var cacheError))
        {
            return cached;
        }

        if (cacheError is not null)
            return NetplayRelayFetchOutcome.Failure(cacheError);
        return NetplayRelayFetchOutcome.Failure(
            "The configured netplay relay directory URL could not be fetched and no recent "
            + $"cache is available: {fetched.Error}");
    }

    /// <summary>The default cache path: <c>ROOK_NET_RELAY_DIRECTORY_CACHE</c> when set, otherwise
    /// the platform cache root plus <c>rook/netplay/relays.json</c>.</summary>
    internal static string ResolveCachePath(string? configured, IPlatformEnvironment? environment)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            var value = configured.Trim();
            try
            {
                return Path.GetFullPath(value);
            }
            catch (Exception exception) when (
                exception is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return value;
            }
        }

        var windows = environment?.IsWindows ?? OperatingSystem.IsWindows();
        var linux = environment?.IsLinux ?? OperatingSystem.IsLinux();
        string root;
        if (windows)
        {
            root = environment?.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
                ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(root))
                root = Path.Combine(Home(environment), "AppData", "Local");
        }
        else if (linux)
        {
            root = environment?.GetEnvironmentVariable("XDG_CACHE_HOME")
                ?? Environment.GetEnvironmentVariable("XDG_CACHE_HOME")
                ?? string.Empty;
            if (string.IsNullOrWhiteSpace(root))
                root = Path.Combine(Home(environment), ".cache");
        }
        else
        {
            root = Path.Combine(Home(environment), "Library", "Caches");
        }

        return Path.Combine(root, "rook", "netplay", "relays.json");
    }

    private static string Home(IPlatformEnvironment? environment)
    {
        var home = environment?.GetFolderPath(Environment.SpecialFolder.UserProfile)
            ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return string.IsNullOrWhiteSpace(home) ? Path.GetTempPath() : home;
    }

    private bool TryReadFreshCache(
        string path,
        string? keyText,
        bool allowUnsigned,
        DateTimeOffset now,
        out NetplayRelayFetchOutcome outcome,
        out string? error)
    {
        outcome = NetplayRelayFetchOutcome.Failure(string.Empty);
        error = null;
        if (!File.Exists(path))
            return false;

        DateTimeOffset writtenAt;
        byte[] bytes;
        try
        {
            writtenAt = new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero);
            var length = new FileInfo(path).Length;
            if (length is <= 0 or > MaxBytes)
            {
                error = "The cached netplay relay directory has an invalid size.";
                return false;
            }
            bytes = File.ReadAllBytes(path);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or ArgumentException
                or NotSupportedException)
        {
            error = "The cached netplay relay directory could not be read.";
            return false;
        }

        if (now - writtenAt > CacheTtl)
        {
            error = "The cached netplay relay directory has expired.";
            return false;
        }

        if (!NetplayRelayDirectory.TryParse(
                bytes, keyText, allowUnsigned, now, out var relays, out error))
        {
            error = "The cached netplay relay directory is not trusted: " + error;
            return false;
        }

        outcome = NetplayRelayFetchOutcome.Success(relays);
        return true;
    }

    private async Task<NetplayRelayFetchOutcome> FetchAsync(Uri url, CancellationToken ct)
    {
        var current = url;
        for (var hop = 0; hop <= MaxRedirects; hop++)
        {
            NetplayRelayHttpResponse response;
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                timeout.CancelAfter(Timeout);
                try
                {
                    response = await _transport.SendAsync(current, timeout.Token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    return NetplayRelayFetchOutcome.Failure(
                        "The netplay relay directory request timed out.");
                }
                catch (Exception exception) when (
                    exception is HttpRequestException or IOException or OperationCanceledException)
                {
                    return NetplayRelayFetchOutcome.Failure(
                        "The netplay relay directory request failed: " + exception.Message);
                }
            }

            if (response.StatusCode is >= 300 and < 400)
            {
                if (hop == MaxRedirects)
                {
                    return NetplayRelayFetchOutcome.Failure(
                        "The netplay relay directory request redirected too many times.");
                }
                if (!TryResolveRedirect(
                        current, response.Location, out var next, out var redirectError))
                {
                    return NetplayRelayFetchOutcome.Failure(redirectError);
                }
                current = next;
                continue;
            }

            if (response.StatusCode is < 200 or >= 300)
            {
                return NetplayRelayFetchOutcome.Failure(
                    $"The netplay relay directory request returned HTTP {response.StatusCode}.");
            }

            var body = response.Body ?? [];
            if (body.Length is <= 0 or > MaxBytes)
            {
                return NetplayRelayFetchOutcome.Failure(
                    $"The netplay relay directory response must be between 1 and {MaxBytes} bytes.");
            }

            return new NetplayRelayFetchOutcome([], null, body);
        }

        return NetplayRelayFetchOutcome.Failure(
            "The netplay relay directory request redirected too many times.");
    }

    private static bool TryResolveRedirect(
        Uri current,
        string? location,
        out Uri next,
        out string error)
    {
        next = current;
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(location))
        {
            error = "The netplay relay directory redirect has no location.";
            return false;
        }
        if (!Uri.TryCreate(current, location, out var resolved)
            || (resolved.Scheme != Uri.UriSchemeHttp && resolved.Scheme != Uri.UriSchemeHttps)
            || string.IsNullOrEmpty(resolved.Host)
            || !string.IsNullOrEmpty(resolved.UserInfo))
        {
            error = "The netplay relay directory redirect must target an absolute http or https "
                + "URL with a host and no credentials.";
            return false;
        }
        next = resolved;
        return true;
    }

    private static void TryWriteCache(string path, byte[] bytes, DateTimeOffset now)
    {
        var directory = Path.GetDirectoryName(path);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);
            File.WriteAllBytes(temp, bytes);
            File.SetLastWriteTimeUtc(temp, now.UtcDateTime);
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or ArgumentException
                or NotSupportedException)
        {
            // A cache write failure never invalidates an otherwise verified response.
            TryDelete(temp);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    internal sealed record NetplayRelayFetchOutcome(
        IReadOnlyList<NetplayRelayEntry> Relays,
        string? Error,
        byte[]? Body = null)
    {
        internal static NetplayRelayFetchOutcome Success(
            IReadOnlyList<NetplayRelayEntry> relays) => new(relays, null);

        internal static NetplayRelayFetchOutcome Failure(string error) => new([], error);
    }
}

/// <summary>The production HTTP transport: a bounded GET that never follows a redirect itself
/// (the fetcher validates each hop), reads at most one byte past the cap, and rejects responses
/// with credentials in the URL before sending.</summary>
internal sealed class HttpClientRelayTransport : INetplayRelayHttpTransport
{
    public async Task<NetplayRelayHttpResponse> SendAsync(Uri url, CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(url.UserInfo))
            throw new HttpRequestException("The netplay relay directory URL carries credentials.");

        using var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            ConnectTimeout = NetplayRelayFetcher.Timeout,
        };
        using var client = new HttpClient(handler) { Timeout = NetplayRelayFetcher.Timeout };
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        using var response = await client.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

        var status = (int)response.StatusCode;
        var location = response.Headers.Location?.ToString();
        if (!response.IsSuccessStatusCode)
            return new NetplayRelayHttpResponse(status, null, location);

        if (response.Content.Headers.ContentLength is > NetplayRelayFetcher.MaxBytes)
            return new NetplayRelayHttpResponse(status, null, location);

        var buffer = new byte[NetplayRelayFetcher.MaxBytes + 1];
        var total = 0;
        await using var stream = await response.Content
            .ReadAsStreamAsync(ct).ConfigureAwait(false);
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total), ct).ConfigureAwait(false);
            if (read == 0)
                break;
            total += read;
        }

        return new NetplayRelayHttpResponse(status, buffer[..total], location);
    }
}

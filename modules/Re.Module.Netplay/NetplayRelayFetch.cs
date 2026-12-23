using System.Globalization;
using System.Net.Http;
using System.Text;
using Re.GameKit;
using Re.Platform;

namespace Re.Module.Netplay;

/// <summary>One raw HTTP response from the registry host. The body is only trusted after
/// <see cref="NetplayRelayDirectory.TryParse"/> or <see cref="NetplayRelayRevocations"/>
/// verifies its signature.</summary>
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

/// <summary>Result of a signed-document URL fetch or fresh-cache read.</summary>
internal sealed record NetplaySignedTransferResult<TPayload>(
    TPayload? Payload,
    string? Error)
    where TPayload : class;

/// <summary>Shared fetch-or-cache pipeline for signed relay documents. It bounds URL validation,
/// document parsing, fresh-cache trust and cache writes identically; callers add only their
/// document-specific payload parser and optional revocation-watermark checks.</summary>
internal static class NetplaySignedDocumentTransfer
{
    internal static bool TryValidateUrl(string url, string label, out string error)
    {
        if (!NetplayRelays.TryValidateUrl(url, out var urlError))
        {
            error = $"The configured {label} URL is invalid: {urlError}";
            return false;
        }
        error = string.Empty;
        return true;
    }

    internal static async Task<NetplaySignedTransferResult<TPayload>> LoadAsync<TPayload>(
        INetplayRelayHttpTransport transport,
        string url,
        string label,
        string resolvedCache,
        DateTimeOffset now,
        Func<byte[], NetplayPayloadParseResult<TPayload>> parse,
        Func<TPayload, DateTimeOffset, bool, string?>? validate,
        Action<TPayload, DateTimeOffset>? onAccepted,
        CancellationToken ct)
        where TPayload : class
    {
        var fetched = await new NetplayRelayFetcher(transport)
            .FetchAsync(new Uri(url.Trim()), ct)
            .ConfigureAwait(false);
        if (fetched.Error is null)
        {
            var parsed = parse(fetched.Body!);
            if (!parsed.Success)
                return new NetplaySignedTransferResult<TPayload>(null, parsed.Error);
            var rejection = validate?.Invoke(parsed.Payload, parsed.IssuedAt, false);
            if (rejection is not null)
                return new NetplaySignedTransferResult<TPayload>(null, rejection);
            NetplayRelayFetcher.TryWriteCache(resolvedCache, fetched.Body!, now);
            onAccepted?.Invoke(parsed.Payload, parsed.IssuedAt);
            return new NetplaySignedTransferResult<TPayload>(parsed.Payload, null);
        }

        if (NetplayRelayFetcher.TryReadFreshCacheBytes(
                resolvedCache, label, now, out var bytes, out var cacheError))
        {
            var parsed = parse(bytes);
            if (!parsed.Success)
                return new NetplaySignedTransferResult<TPayload>(
                    null, $"The cached {label} is not trusted: " + parsed.Error);
            var rejection = validate?.Invoke(parsed.Payload, parsed.IssuedAt, true);
            if (rejection is not null)
                return new NetplaySignedTransferResult<TPayload>(null, rejection);
            onAccepted?.Invoke(parsed.Payload, parsed.IssuedAt);
            return new NetplaySignedTransferResult<TPayload>(parsed.Payload, null);
        }

        if (cacheError is not null)
            return new NetplaySignedTransferResult<TPayload>(null, cacheError);
        return new NetplaySignedTransferResult<TPayload>(
            null,
            $"The configured {label} URL could not be fetched and no recent cache is available: "
            + fetched.Error);
    }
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
        if (!NetplaySignedDocumentTransfer.TryValidateUrl(
                url, NetplayRelayDirectory.Shape.Label, out var urlError))
        {
            return NetplayRelayFetchOutcome.Failure(urlError);
        }

        var resolvedCache = ResolveCachePath(cachePath, environment);
        var transferred = await NetplaySignedDocumentTransfer
            .LoadAsync<IReadOnlyList<NetplayRelayEntry>>(
                _transport,
                url,
                NetplayRelayDirectory.Shape.Label,
                resolvedCache,
                now,
                bytes => ParseBytes(bytes, keyText, allowUnsigned, now),
                validate: null,
                onAccepted: null,
                ct)
            .ConfigureAwait(false);
        return transferred.Error is null
            ? NetplayRelayFetchOutcome.Success(transferred.Payload!)
            : NetplayRelayFetchOutcome.Failure(transferred.Error);
    }

    private static NetplayPayloadParseResult<IReadOnlyList<NetplayRelayEntry>> ParseBytes(
        byte[] bytes,
        string? keyText,
        bool allowUnsigned,
        DateTimeOffset now) =>
        NetplayRelayDirectory.TryParse(
            bytes, keyText, allowUnsigned, now, out var relays, out var error)
            ? NetplayPayloadParseResult<IReadOnlyList<NetplayRelayEntry>>.Ok(relays)
            : NetplayPayloadParseResult<IReadOnlyList<NetplayRelayEntry>>.Fail(error);

    /// <summary>The default cache path: <c>ROOK_NET_RELAY_DIRECTORY_CACHE</c> when set, otherwise
    /// the platform cache root plus <c>rook/netplay/relays.json</c>.</summary>
    internal static string ResolveCachePath(
        string? configured, IPlatformEnvironment? environment, string fileName = "relays.json")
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

        return Path.Combine(root, "rook", "netplay", fileName);
    }

    private static string Home(IPlatformEnvironment? environment)
    {
        var home = environment?.GetFolderPath(Environment.SpecialFolder.UserProfile)
            ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return string.IsNullOrWhiteSpace(home) ? Path.GetTempPath() : home;
    }

    /// <summary>Reads a cache file only when it exists and was written within <see cref="CacheTtl"/>.
    /// The caller verifies the bytes with the document's own parser; a read failure or staleness
    /// is returned as <paramref name="error"/> so a configured source refuses instead of falling
    /// through. <paramref name="label"/> names the document in messages.</summary>
    internal static bool TryReadFreshCacheBytes(
        string path,
        string label,
        DateTimeOffset now,
        out byte[] bytes,
        out string? error)
    {
        bytes = [];
        error = null;
        if (!File.Exists(path))
            return false;

        DateTimeOffset writtenAt;
        try
        {
            writtenAt = new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero);
            var length = new FileInfo(path).Length;
            if (length is <= 0 or > MaxBytes)
            {
                error = $"The cached {label} has an invalid size.";
                return false;
            }
            bytes = File.ReadAllBytes(path);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or ArgumentException
                or NotSupportedException)
        {
            error = $"The cached {label} could not be read.";
            return false;
        }

        if (now - writtenAt > CacheTtl)
        {
            error = $"The cached {label} has expired.";
            return false;
        }

        return true;
    }

    internal async Task<NetplayRelayFetchOutcome> FetchAsync(Uri url, CancellationToken ct)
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

    internal static void TryWriteCache(string path, byte[] bytes, DateTimeOffset now)
    {
        try
        {
            var target = Path.GetFullPath(path);
            var directory = Path.GetDirectoryName(target)
                ?? throw new ArgumentException("The cache path has no directory.", nameof(path));
            var fileName = Path.GetFileName(target);
            if (string.IsNullOrEmpty(fileName))
                throw new ArgumentException("The cache path has no file name.", nameof(path));
            if (new DirectoryInfo(directory).LinkTarget is not null)
            {
                throw new PathSafetyException(
                    $"Refusing to write the cache through linked '{directory}'.");
            }
            using var set = new ConfinedFileSet(directory);
            set.Write(fileName, bytes);
            set.Commit();
            File.SetLastWriteTimeUtc(target, now.UtcDateTime);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or ArgumentException
                or NotSupportedException or PathSafetyException)
        {
            // A cache write failure never invalidates an otherwise verified response.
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

/// <summary>Fetches a registry-published signed <c>relay-revocations.json</c> over HTTP(S),
/// verifies it with the revocation parser, and caches only the verified bytes. A fetch failure
/// may use a cache no older than <see cref="NetplayRelayFetcher.CacheTtl"/>; an invalid or stale
/// cache refuses host/join instead of silently keeping revoked relays.</summary>
internal sealed class NetplayRevocationsFetcher
{
    private static readonly string[] WatermarkFormats =
    [
        "yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'",
        "yyyy-MM-dd'T'HH:mm:ss.fffffffzzz",
    ];

    private readonly INetplayRelayHttpTransport _transport;

    internal NetplayRevocationsFetcher(INetplayRelayHttpTransport? transport = null) =>
        _transport = transport ?? new HttpClientRelayTransport();

    /// <summary>Returns the verified revoked URLs from the URL or a fresh cache. On any failure
    /// returns an error suitable for the <c>netplay.relay-revocations</c> refusal.</summary>
    internal async Task<NetplayRevocationFetchOutcome> LoadAsync(
        string url,
        string? keyText,
        string? cachePath,
        IPlatformEnvironment? environment,
        DateTimeOffset now,
        CancellationToken ct)
    {
        if (!NetplaySignedDocumentTransfer.TryValidateUrl(
                url, NetplayRelayRevocations.Shape.Label, out var urlError))
        {
            return NetplayRevocationFetchOutcome.Failure(urlError);
        }

        var resolvedCache = NetplayRelayFetcher.ResolveCachePath(
            cachePath, environment, NetplayRelayRevocations.CacheFileName);
        var watermarkPath = WatermarkPath(resolvedCache);
        if (!TryReadWatermark(watermarkPath, out var watermark, out var watermarkError))
            return NetplayRevocationFetchOutcome.Failure(watermarkError!);

        var transferred = await NetplaySignedDocumentTransfer
            .LoadAsync<IReadOnlySet<string>>(
                _transport,
                url,
                NetplayRelayRevocations.Shape.Label,
                resolvedCache,
                now,
                bytes => ParseBytes(bytes, keyText, now),
                validate: (_, issuedAt, cached) =>
                {
                    if (watermark is { } floor && issuedAt < floor)
                    {
                        return cached
                            ? "The cached netplay relay revocation is older than the recorded "
                                + "revocation watermark (possible rollback)."
                            : "The fetched netplay relay revocation is older than the recorded "
                                + "revocation watermark.";
                    }
                    return null;
                },
                onAccepted: (_, issuedAt) =>
                {
                    if (watermark is null || issuedAt > watermark)
                        TryWriteWatermark(watermarkPath, issuedAt, now);
                },
                ct)
            .ConfigureAwait(false);
        if (transferred.Error is not null)
            return NetplayRevocationFetchOutcome.Failure(transferred.Error);
        return NetplayRevocationFetchOutcome.Success(transferred.Payload!);
    }

    private static NetplayPayloadParseResult<IReadOnlySet<string>> ParseBytes(
        byte[] bytes,
        string? keyText,
        DateTimeOffset now)
    {
        if (!NetplayRelayRevocations.TryParse(
                bytes,
                keyText,
                now,
                out var revoked,
                out var issuedAt,
                out var error))
        {
            return NetplayPayloadParseResult<IReadOnlySet<string>>.Fail(error);
        }
        return NetplayPayloadParseResult<IReadOnlySet<string>>.Ok(revoked, issuedAt);
    }

    internal static string WatermarkPath(string cachePath) => cachePath + ".watermark";

    private static bool TryReadWatermark(
        string path,
        out DateTimeOffset? watermark,
        out string? error)
    {
        watermark = null;
        error = null;
        try
        {
            if (!File.Exists(path))
                return true;
            var file = new FileInfo(path);
            if (file.Length is <= 0 or > 128)
            {
                error = "The cached netplay relay revocation watermark is not valid.";
                return false;
            }
            var text = File.ReadAllText(path).Trim();
            if (!DateTimeOffset.TryParseExact(
                    text,
                    WatermarkFormats,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                    out var value))
            {
                error = "The cached netplay relay revocation watermark is not valid.";
                return false;
            }
            watermark = value.ToUniversalTime();
            return true;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or ArgumentException
                or NotSupportedException or DecoderFallbackException)
        {
            error = "The cached netplay relay revocation watermark could not be read.";
            return false;
        }
    }

    private static void TryWriteWatermark(
        string path,
        DateTimeOffset issuedAt,
        DateTimeOffset now) =>
        NetplayRelayFetcher.TryWriteCache(
            path,
            Encoding.UTF8.GetBytes(
                issuedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture)),
            now);

    internal sealed record NetplayRevocationFetchOutcome(
        IReadOnlySet<string>? Revoked,
        string? Error)
    {
        internal static NetplayRevocationFetchOutcome Success(IReadOnlySet<string> revoked) =>
            new(revoked, null);

        internal static NetplayRevocationFetchOutcome Failure(string error) => new(null, error);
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

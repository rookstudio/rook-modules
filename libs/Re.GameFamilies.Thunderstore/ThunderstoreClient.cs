using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Re.GameFamilies.Thunderstore;

/// <summary>The Thunderstore HTTP client for one community. Every request carries the community's
/// User-Agent; 404, 429 and transport failures become typed exceptions. Redirects are followed
/// manually so every hop stays on an allowed HTTPS origin. The client never authenticates, never
/// publishes, never writes files and never touches a game directory.</summary>
public sealed class ThunderstoreClient : IThunderstoreClient, IDisposable
{
    /// <summary>The maximum number of redirects one request may follow.</summary>
    public const int MaxRedirects = 5;

    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web);

    private readonly ThunderstoreCommunity _community;
    private readonly HttpClient _http;

    /// <summary>Creates a client for the community. When no handler is supplied the client owns a
    /// <see cref="SocketsHttpHandler"/> with redirects disabled and decompression enabled.</summary>
    public ThunderstoreClient(ThunderstoreCommunity community, HttpMessageHandler? handler = null)
    {
        ArgumentNullException.ThrowIfNull(community);
        _community = community;
        var owned = handler is null;
        handler ??= new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All,
        };
        _http = new HttpClient(handler, disposeHandler: owned)
        {
            BaseAddress = community.BaseAddress,
        };
        _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", community.UserAgent);
    }

    /// <summary>Reads the newest matching packages; <paramref name="limit"/> is clamped to 1-100.
    /// Name matches rank above description-only hits.</summary>
    public async Task<ThunderstoreSearchPage> SearchAsync(
        string query,
        int limit,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        ct.ThrowIfCancellationRequested();
        var take = Math.Clamp(limit, 1, 100);
        var packages = new List<ThunderstorePackageSummary>();
        var total = 0;
        // Fetch enough rows to rank name matches first: the q= parameter also matches descriptions
        // and dependency text, so the package a person typed can sit below unrelated recent mods.
        var fetch = Math.Min(100, Math.Max(25, take * 5));
        for (var page = 1; packages.Count < fetch && page <= 20; page++)
        {
            var uri = new Uri(
                _community.BaseAddress,
                $"api/cyberstorm/listing/{Uri.EscapeDataString(_community.Slug)}/"
                + $"?ordering=last-updated&page={page}&q={Uri.EscapeDataString(query)}");
            var document = await GetJsonAsync<SearchDto>(uri, ct).ConfigureAwait(false);
            total = document.Count;
            var results = document.Results ?? [];
            if (results.Count == 0)
                break;
            packages.AddRange(results.Select(Map));
            if (results.Count < 25)
                break;
        }
        return new ThunderstoreSearchPage(
            Rank(packages, query).Take(take).ToArray(),
            total);
    }

    /// <summary>Reads the latest package version.</summary>
    public async Task<ThunderstorePackageVersion> GetLatestAsync(
        string @namespace,
        string name,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var uri = PackageUri(@namespace, name);
        var document = await GetJsonAsync<PackageDto>(uri, ct).ConfigureAwait(false);
        if (document.Latest is null)
        {
            throw new ThunderstoreNotFoundException(
                $"Thunderstore package {@namespace}/{name} has no published version.");
        }
        var version = MapVersion(document.Latest);
        EnsureIdentity(@namespace, name, requestedVersion: null, version);
        return version;
    }

    /// <summary>Reads one exact package version.</summary>
    public async Task<ThunderstorePackageVersion> GetVersionAsync(
        string @namespace,
        string name,
        string version,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var uri = new Uri(
            _community.BaseAddress,
            $"api/experimental/package/{Uri.EscapeDataString(@namespace)}/"
            + $"{Uri.EscapeDataString(name)}/{Uri.EscapeDataString(version)}/");
        var document = await GetJsonAsync<VersionDto>(uri, ct).ConfigureAwait(false);
        var mapped = MapVersion(document);
        EnsureIdentity(@namespace, name, version, mapped);
        return mapped;
    }

    /// <summary>Downloads one package archive, caps its size, proves its manifest identity and
    /// returns the lower-case SHA-256 of the bytes.</summary>
    public async Task<ThunderstoreDownload> DownloadAsync(
        ThunderstorePackageVersion version,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(version);
        ct.ThrowIfCancellationRequested();
        if (!Uri.TryCreate(version.DownloadUrl, UriKind.Absolute, out var uri))
        {
            throw new ThunderstoreVerificationException(
                ThunderstoreVerificationCodes.Host,
                $"{version.FullVersion} has no absolute download URL.");
        }
        using var response = await SendAsync(HttpMethod.Get, uri, "application/octet-stream", ct)
            .ConfigureAwait(false);
        await EnsureSuccessAsync(response, $"download {version.FullVersion}", ct)
            .ConfigureAwait(false);
        var bytes = await ReadCappedAsync(
            response,
            _community.MaxDownloadBytes,
            $"archive for {version.FullVersion}",
            ct).ConfigureAwait(false);
        EnsureManifestIdentity(bytes, version);
        var source = response.RequestMessage?.RequestUri?.ToString() ?? version.DownloadUrl;
        return new ThunderstoreDownload(
            bytes,
            Re.GameKit.AtomicFile.Sha256(bytes),
            bytes.LongLength,
            source);
    }

    /// <summary>The default handler and HTTP client are released with the client.</summary>
    public void Dispose() => _http.Dispose();

    private static IEnumerable<ThunderstorePackageSummary> Rank(
        IReadOnlyList<ThunderstorePackageSummary> packages,
        string query)
    {
        var text = query.Trim();
        if (text.Length == 0)
            return packages;
        return packages
            .Select((package, index) => (package, index, rank: RankOf(package, text)))
            .OrderBy(item => item.rank)
            .ThenBy(item => item.index)
            .Select(item => item.package);
    }

    private static int RankOf(ThunderstorePackageSummary package, string query)
    {
        if (package.Name.Equals(query, StringComparison.OrdinalIgnoreCase)
            || package.FullName.Equals(query, StringComparison.OrdinalIgnoreCase)
            || package.Key.Equals(query, StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }
        if (package.Name.StartsWith(query, StringComparison.OrdinalIgnoreCase))
            return 1;
        if (package.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
            return 2;
        if (package.FullName.Contains(query, StringComparison.OrdinalIgnoreCase))
            return 3;
        if (package.Namespace.Contains(query, StringComparison.OrdinalIgnoreCase))
            return 4;
        return 5;
    }

    private Uri PackageUri(string @namespace, string name) =>
        new(
            _community.BaseAddress,
            $"api/experimental/package/{Uri.EscapeDataString(@namespace)}/"
            + $"{Uri.EscapeDataString(name)}/");

    private async Task<T> GetJsonAsync<T>(Uri uri, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Get, uri, "application/json", ct)
            .ConfigureAwait(false);
        await EnsureSuccessAsync(response, uri.AbsolutePath, ct).ConfigureAwait(false);
        var bytes = await ReadCappedAsync(
            response,
            _community.MaxMetadataBytes,
            $"metadata for {uri.AbsolutePath}",
            ct).ConfigureAwait(false);
        try
        {
            return JsonSerializer.Deserialize<T>(bytes, JsonOptions)
                ?? throw new ThunderstoreNetworkException(
                    $"Thunderstore returned an empty document for {uri.AbsolutePath}.");
        }
        catch (JsonException exception)
        {
            throw new ThunderstoreNetworkException(
                $"Thunderstore returned an unreadable document for {uri.AbsolutePath}: "
                + exception.Message,
                exception);
        }
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method,
        Uri uri,
        string accept,
        CancellationToken ct)
    {
        ValidateTarget(uri, redirect: false);
        var current = uri;
        var redirects = 0;
        while (true)
        {
            using var request = new HttpRequestMessage(method, current);
            request.Headers.TryAddWithoutValidation("Accept", accept);
            HttpResponseMessage response;
            try
            {
                response = await _http
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                    .ConfigureAwait(false);
            }
            catch (HttpRequestException exception)
            {
                throw new ThunderstoreNetworkException(
                    $"Could not reach Thunderstore: {exception.Message}", exception);
            }
            catch (TaskCanceledException exception) when (!ct.IsCancellationRequested)
            {
                throw new ThunderstoreNetworkException(
                    "Thunderstore did not answer in time.", exception);
            }
            if (!IsRedirect(response.StatusCode))
                return response;
            var status = response.StatusCode;
            var location = response.Headers.Location;
            response.Dispose();
            if (++redirects > MaxRedirects)
            {
                throw new ThunderstoreVerificationException(
                    ThunderstoreVerificationCodes.Redirect,
                    $"Thunderstore redirected more than {MaxRedirects} times.");
            }
            if (location is null)
            {
                throw new ThunderstoreVerificationException(
                    ThunderstoreVerificationCodes.Redirect,
                    $"Thunderstore answered {status} without a location.");
            }
            current = location.IsAbsoluteUri ? location : new Uri(current, location);
            ValidateTarget(current, redirect: true);
        }
    }

    private void ValidateTarget(Uri uri, bool redirect)
    {
        var code = redirect
            ? ThunderstoreVerificationCodes.Redirect
            : ThunderstoreVerificationCodes.Host;
        if (!uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps)
        {
            throw new ThunderstoreVerificationException(
                code, $"Thunderstore target '{uri}' is not an absolute HTTPS URL.");
        }
        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new ThunderstoreVerificationException(
                code, "Thunderstore target carries credentials.");
        }
        if (!_community.AllowedHosts.Contains(uri.Host))
        {
            throw new ThunderstoreVerificationException(
                code, $"Thunderstore target host '{uri.Host}' is not allowed.");
        }
    }

    private static bool IsRedirect(HttpStatusCode status) =>
        status is HttpStatusCode.MovedPermanently
            or HttpStatusCode.Found
            or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;

    private static async Task<byte[]> ReadCappedAsync(
        HttpResponseMessage response,
        long cap,
        string description,
        CancellationToken ct)
    {
        if (response.Content is null)
            return [];
        if (response.Content.Headers.ContentLength is { } declared && declared > cap)
        {
            throw new ThunderstoreVerificationException(
                ThunderstoreVerificationCodes.Size,
                $"{description} declares {declared} bytes, over the {cap} byte cap.");
        }
        await using var stream = await response.Content.ReadAsStreamAsync(ct)
            .ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        long total = 0;
        int read;
        while ((read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (total > cap)
            {
                throw new ThunderstoreVerificationException(
                    ThunderstoreVerificationCodes.Size,
                    $"{description} exceeded the {cap} byte cap.");
            }
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    private static async Task EnsureSuccessAsync(
        HttpResponseMessage response,
        string request,
        CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
            return;
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            throw new ThunderstoreNotFoundException($"Thunderstore has no {request}.");
        }
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            throw new ThunderstoreRateLimitedException(
                "Thunderstore rate-limited the request; wait a moment and retry.");
        }
        var detail = string.Empty;
        try
        {
            var body = await ReadCappedAsync(response, 4096, $"error for {request}", ct)
                .ConfigureAwait(false);
            detail = System.Text.Encoding.UTF8.GetString(body);
        }
        catch (Exception exception) when (exception is ThunderstoreException
            or HttpRequestException
            or InvalidOperationException)
        {
            // The status code is the useful part when the body is unreadable.
        }
        throw new ThunderstoreNetworkException(
            $"Thunderstore answered {(int)response.StatusCode} for {request}"
            + (string.IsNullOrWhiteSpace(detail) ? "." : $": {Trim(detail)}"));
    }

    private static string Trim(string text)
    {
        var single = string.Join(' ', text.Split(
            ['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return single.Length <= 200 ? single : single[..200] + "...";
    }

    private static void EnsureIdentity(
        string @namespace,
        string name,
        string? requestedVersion,
        ThunderstorePackageVersion version)
    {
        if (!version.Namespace.Equals(@namespace, StringComparison.OrdinalIgnoreCase)
            || !version.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
        {
            throw new ThunderstoreVerificationException(
                ThunderstoreVerificationCodes.Identity,
                $"Thunderstore answered {@namespace}/{name} as "
                + $"{version.Namespace}/{version.Name}.");
        }
        if (version.Version.Length == 0)
        {
            throw new ThunderstoreVerificationException(
                ThunderstoreVerificationCodes.Identity,
                $"Thunderstore answered {@namespace}/{name} without a version.");
        }
        if (requestedVersion is not null
            && !version.Version.Equals(requestedVersion, StringComparison.Ordinal))
        {
            throw new ThunderstoreVerificationException(
                ThunderstoreVerificationCodes.Identity,
                $"Thunderstore answered {@namespace}/{name}@{requestedVersion} as "
                + $"{version.Version}.");
        }
    }

    private void EnsureManifestIdentity(
        byte[] archive,
        ThunderstorePackageVersion version)
    {
        IReadOnlyList<Re.GameKit.ArchiveEntryData> entries;
        try
        {
            entries = Re.GameKit.Archives.ReadAll(
                archive,
                new Re.GameKit.ArchiveLimits
                {
                    MaxEntryBytes = _community.MaxDownloadBytes,
                    MaxTotalBytes = _community.MaxDownloadBytes,
                });
        }
        catch (Exception exception) when (exception is Re.GameKit.ArchiveLimitException
            or Re.GameKit.PathSafetyException
            or InvalidDataException)
        {
            throw new ThunderstoreVerificationException(
                ThunderstoreVerificationCodes.Manifest,
                $"{version.FullVersion} is not a readable package archive.",
                exception);
        }
        var manifest = entries.FirstOrDefault(entry =>
            !entry.IsDirectory
            && string.Equals(entry.Path, "manifest.json", StringComparison.Ordinal));
        if (manifest is null)
        {
            throw new ThunderstoreVerificationException(
                ThunderstoreVerificationCodes.Manifest,
                $"{version.FullVersion} has no root manifest.json.");
        }
        ManifestDto? document;
        try
        {
            document = JsonSerializer.Deserialize<ManifestDto>(manifest.Content, JsonOptions);
        }
        catch (JsonException exception)
        {
            throw new ThunderstoreVerificationException(
                ThunderstoreVerificationCodes.Manifest,
                $"{version.FullVersion} has a malformed manifest.json.",
                exception);
        }
        // Thunderstore's manifest v1 carries name/version but not the authoritative namespace:
        // the namespace is the upload path, and community reuploads of BepInEx keep the original
        // owner in `namespace`. Require name and version, which the format does guarantee.
        if (document is null
            || string.IsNullOrWhiteSpace(document.Name)
            || string.IsNullOrWhiteSpace(document.VersionNumber))
        {
            throw new ThunderstoreVerificationException(
                ThunderstoreVerificationCodes.Manifest,
                $"{version.FullVersion} has an incomplete manifest.json.");
        }
        if (!document.Name.Equals(version.Name, StringComparison.OrdinalIgnoreCase)
            || !document.VersionNumber.Equals(version.Version, StringComparison.Ordinal))
        {
            throw new ThunderstoreVerificationException(
                ThunderstoreVerificationCodes.Identity,
                $"{version.FullVersion} archive manifest names "
                + $"{document.Name}@{document.VersionNumber}.");
        }
    }

    private static ThunderstorePackageSummary Map(ListingDto listing) =>
        new(
            listing.Namespace ?? string.Empty,
            listing.Name ?? string.Empty,
            listing.Description,
            listing.DownloadCount,
            ParseDate(listing.LastUpdated),
            listing.Deprecated,
            listing.IconUrl);

    private static ThunderstorePackageVersion MapVersion(VersionDto version) =>
        new(
            version.Namespace ?? string.Empty,
            version.Name ?? string.Empty,
            version.VersionNumber ?? string.Empty,
            version.Description,
            version.DownloadUrl ?? string.Empty,
            version.Dependencies ?? [],
            version.Icon);

    private static DateTimeOffset? ParseDate(string? value) =>
        DateTimeOffset.TryParse(value, out var parsed) ? parsed : null;

    private sealed class SearchDto
    {
        public int Count { get; set; }

        public List<ListingDto>? Results { get; set; }
    }

    private sealed class ListingDto
    {
        [JsonPropertyName("namespace")]
        public string? Namespace { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("description")]
        public string? Description { get; set; }

        [JsonPropertyName("download_count")]
        public long DownloadCount { get; set; }

        [JsonPropertyName("last_updated")]
        public string? LastUpdated { get; set; }

        [JsonPropertyName("is_deprecated")]
        public bool Deprecated { get; set; }

        [JsonPropertyName("icon_url")]
        public string? IconUrl { get; set; }
    }

    private sealed class PackageDto
    {
        public VersionDto? Latest { get; set; }
    }

    private sealed class VersionDto
    {
        [JsonPropertyName("namespace")]
        public string? Namespace { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("version_number")]
        public string? VersionNumber { get; set; }

        [JsonPropertyName("description")]
        public string? Description { get; set; }

        [JsonPropertyName("download_url")]
        public string? DownloadUrl { get; set; }

        [JsonPropertyName("icon")]
        public string? Icon { get; set; }

        [JsonPropertyName("dependencies")]
        public List<string>? Dependencies { get; set; }
    }

    private sealed class ManifestDto
    {
        [JsonPropertyName("namespace")]
        public string? Namespace { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("version_number")]
        public string? VersionNumber { get; set; }
    }
}

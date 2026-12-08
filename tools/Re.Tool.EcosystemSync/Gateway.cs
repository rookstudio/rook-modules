using System.Net;
using System.Text.Json;
using Re.GameFamilies.BepInEx;
using Re.GameFamilies.Thunderstore;
using Re.GameKit;

namespace Re.Tool.EcosystemSync;

/// <summary>The fetched schema bytes and the revision header they came with.</summary>
internal sealed record FetchedSchema(byte[] Bytes, string LastModified);

/// <summary>The only network seam of the generator: the ecosystem schema, per-community loader
/// discovery and loader archive resolution. Network failures are typed sync errors.</summary>
internal sealed class Gateway : IDisposable
{
    private const string UserAgent = "Rook-EcosystemSync/1.0 (+https://github.com/rookstudio/rook-modules)";
    private const long MaxSchemaBytes = 32L * 1024 * 1024;

    private readonly HttpClient _http = new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
    })
    {
        Timeout = TimeSpan.FromSeconds(120),
    };

    public Gateway()
    {
        _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UserAgent);
    }

    /// <summary>Fetches the live ecosystem schema and its Last-Modified date.</summary>
    public async Task<FetchedSchema> FetchSchemaAsync(CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, SnapshotDocument.DefaultUrl);
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        using var response = await _http
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new SyncException(
                $"The ecosystem schema returned {(int)response.StatusCode} "
                + $"{response.ReasonPhrase}.");
        }
        var lastModified = response.Content.Headers.LastModified is { } value
            ? value.UtcDateTime.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)
            : DateTimeOffset.UtcNow.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        var declared = response.Content.Headers.ContentLength;
        if (declared is > MaxSchemaBytes)
            throw new SyncException($"The ecosystem schema declares {declared} bytes, over the cap.");
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var memory = new MemoryStream();
        var buffer = new byte[81_920];
        long total = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (total > MaxSchemaBytes)
                throw new SyncException("The ecosystem schema exceeded the size cap.");
            memory.Write(buffer, 0, read);
        }
        return new FetchedSchema(memory.ToArray(), lastModified);
    }

    /// <summary>The community's BepInEx loader package: the autolisted package when present,
    /// otherwise the most-downloaded known loader package in that community's listing. One page of
    /// the community search is enough; a missing hit is a catalog reason, not an error.</summary>
    public async Task<string?> ResolveCommunityLoaderAsync(
        SnapshotGame game,
        IReadOnlySet<string> bepinexPackages,
        CancellationToken ct)
    {
        var uri = new Uri(
            "https://thunderstore.io/api/cyberstorm/listing/" + Uri.EscapeDataString(game.Id) + "/"
            + "?ordering=last-updated&page=1&q=" + Uri.EscapeDataString("BepInExPack"));
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        using var response = await _http
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        if (!response.IsSuccessStatusCode)
        {
            throw new SyncException(
                $"Loader search for '{game.Id}' returned {(int)response.StatusCode}.");
        }
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        ListingDto? listing;
        try
        {
            listing = await JsonSerializer.DeserializeAsync<ListingDto>(
                stream, new JsonSerializerOptions(JsonSerializerDefaults.Web), ct)
                .ConfigureAwait(false);
        }
        catch (JsonException exception)
        {
            throw new SyncException($"Loader search for '{game.Id}' is unreadable: {exception.Message}");
        }
        var hits = (listing?.Results ?? [])
            .Where(result => result is not null
                && bepinexPackages.Contains($"{result.Namespace}-{result.Name}"))
            .Select(result => (
                PackageId: $"{result!.Namespace}-{result.Name}",
                result!.DownloadCount))
            .Distinct()
            .ToArray();
        if (hits.Length == 0)
            return null;
        var autolist = game.AutolistPackageIds
            .FirstOrDefault(id => hits.Any(hit =>
                string.Equals(hit.PackageId, id, StringComparison.Ordinal)));
        if (!string.IsNullOrWhiteSpace(autolist))
            return autolist;
        return hits
            .OrderByDescending(hit => hit.DownloadCount)
            .ThenBy(hit => hit.PackageId, StringComparer.Ordinal)
            .First()
            .PackageId;
    }

    /// <summary>Resolves the latest version of a loader package, downloads its exact archive and
    /// derives the runtime allowlist from the bytes.</summary>
    public async Task<LoaderPin> ResolveLoaderAsync(
        string packageId,
        string? rootFolderHint,
        CancellationToken ct)
    {
        var (owner, name) = SnapshotDocument.SplitPackageId(packageId);
        if (owner.Length == 0 || name.Length == 0)
            throw new SyncException($"Loader package '{packageId}' is not Owner-Name.");
        if (!PathSafety.TryFileStem(name, 128, out var reason))
            throw new SyncException($"Loader package name '{name}' is unsafe: {reason}");
        using var client = new ThunderstoreClient(ThunderstoreCommunity.Default("ecosystem", UserAgent));
        ThunderstorePackageVersion version;
        ThunderstoreDownload download;
        try
        {
            version = await client.GetLatestAsync(owner, name, ct).ConfigureAwait(false);
            download = await client.DownloadAsync(version, ct).ConfigureAwait(false);
        }
        catch (ThunderstoreException exception)
        {
            throw new SyncException($"loader '{packageId}': {exception.Message}", exception);
        }

        var hint = string.IsNullOrWhiteSpace(rootFolderHint) ? null : rootFolderHint;
        BepInExLoaderArchiveContent content;
        try
        {
            content = BepInExLoaderArchive.Read(download.Bytes, hint);
        }
        catch (InvalidDataException) when (HasBepInEx6Preloader(download.Bytes))
        {
            // BepInEx 6 IL2CPP packs are a different loader generation. Record the pin so the
            // catalog names the reason and a later sync does not download it again.
            return new LoaderPin
            {
                PackageId = packageId,
                Owner = owner,
                Name = name,
                Version = version.Version,
                Sha256 = download.Sha256,
                RootFolder = ObservedRoot(download.Bytes) ?? hint ?? "loader",
                Status = LoaderPin.StatusUnsupported,
                Reason = ThunderstoreCatalogGame.ReasonLoaderVersion,
            };
        }
        catch (InvalidDataException exception)
        {
            throw new SyncException($"loader '{packageId}': {exception.Message}", exception);
        }
        if (content.AllowedPaths.Any(path =>
                path.Contains('/', StringComparison.Ordinal)
                && !path.StartsWith("BepInEx/", StringComparison.Ordinal)
                && !path.StartsWith("doorstop_libs/", StringComparison.Ordinal))
            || content.TopLevelFiles.Any(path =>
                path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)))
        {
            // The family only owns BepInEx/, doorstop_libs/ and non-executable root files.
            return new LoaderPin
            {
                PackageId = packageId,
                Owner = owner,
                Name = name,
                Version = version.Version,
                Sha256 = download.Sha256,
                RootFolder = content.RootFolder,
                Status = LoaderPin.StatusUnsupported,
                Reason = ThunderstoreCatalogGame.ReasonLoaderLayout,
            };
        }
        return new LoaderPin
        {
            PackageId = packageId,
            Owner = owner,
            Name = name,
            Version = version.Version,
            Sha256 = download.Sha256,
            RootFolder = content.RootFolder,
            TopLevelFiles = content.TopLevelFiles,
            AllowedPaths = content.AllowedPaths,
        };
    }

    private static bool HasBepInEx6Preloader(byte[] zip)
    {
        try
        {
            return Archives.ReadAll(zip).Any(entry => !entry.IsDirectory
                && entry.Path.EndsWith(
                    "BepInEx/core/BepInEx.Preloader.Core.dll", StringComparison.Ordinal));
        }
        catch (Exception exception) when (exception is PathSafetyException or ArchiveLimitException)
        {
            return false;
        }
    }

    private static string? ObservedRoot(byte[] zip)
    {
        try
        {
            var roots = Archives.ReadAll(zip)
                .Where(entry => !entry.IsDirectory)
                .Select(entry => entry.Path.Split('/', 2)[0])
                .Where(root => root.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            return roots.Length == 1 ? roots[0] : null;
        }
        catch (Exception exception) when (exception is PathSafetyException or ArchiveLimitException)
        {
            return null;
        }
    }

    public void Dispose() => _http.Dispose();

    private sealed class ListingDto
    {
        public List<ResultDto>? Results { get; set; }
    }

    private sealed class ResultDto
    {
        public string? Namespace { get; set; }
        public string? Name { get; set; }
        public long DownloadCount { get; set; }
    }
}

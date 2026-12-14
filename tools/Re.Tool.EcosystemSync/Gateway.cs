using System.Net;
using System.Text.Json;
using Re.GameFamilies.Loaders;
using Re.GameFamilies.Content;
using Re.GameFamilies.Thunderstore;
using Re.GameKit;
using Re.GameFamilies.Recipes;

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
        var hits = await QueryLoaderHitsAsync(game.Id, "BepInExPack", bepinexPackages, ct)
            .ConfigureAwait(false);
        if (hits.Count == 0)
        {
            // Several communities list the loader as "BepInEx" (for example xiaoye97-BepInEx
            // for Dyson Sphere Program) rather than "BepInExPack".
            hits = await QueryLoaderHitsAsync(game.Id, "BepInEx", bepinexPackages, ct)
                .ConfigureAwait(false);
        }
        if (hits.Count == 0)
            return null;
        var autolist = game.AutolistPackageIds
            .FirstOrDefault(id => hits.ContainsKey(id));
        if (!string.IsNullOrWhiteSpace(autolist))
            return autolist;
        return hits
            .OrderByDescending(hit => hit.Value)
            .ThenBy(hit => hit.Key, StringComparer.Ordinal)
            .First()
            .Key;
    }

    private async Task<IReadOnlyDictionary<string, long>> QueryLoaderHitsAsync(
        string community,
        string query,
        IReadOnlySet<string> bepinexPackages,
        CancellationToken ct)
    {
        var uri = new Uri(
            "https://thunderstore.io/api/cyberstorm/listing/"
            + Uri.EscapeDataString(community) + "/?ordering=last-updated&page=1&q="
            + Uri.EscapeDataString(query));
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        using var response = await _http
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return new Dictionary<string, long>(StringComparer.Ordinal);
        if (!response.IsSuccessStatusCode)
        {
            throw new SyncException(
                $"Loader search for '{community}' returned {(int)response.StatusCode}.");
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
            throw new SyncException(
                $"Loader search for '{community}' is unreadable: {exception.Message}");
        }
        var hits = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var result in listing?.Results ?? [])
        {
            if (result is null)
                continue;
            var packageId = $"{result.Namespace}-{result.Name}";
            if (!bepinexPackages.Contains(packageId))
                continue;
            hits[packageId] = hits.TryGetValue(packageId, out var downloads)
                ? Math.Max(downloads, result.DownloadCount)
                : result.DownloadCount;
        }
        return hits;
    }

    /// <summary>Resolves the latest version of a loader package, downloads its exact archive and
    /// derives the runtime allowlist from the bytes.</summary>
    public async Task<LoaderPin> ResolveLoaderAsync(
        string packageId,
        string? rootFolderHint,
        string? expectedSha256,
        CancellationToken ct)
    {
        var (owner, name) = SnapshotDocument.SplitPackageId(packageId);
        if (owner.Length == 0 || name.Length == 0)
            throw new SyncException($"Loader package '{packageId}' is not Owner-Name.");
        if (!PathSafety.TryFileStem(owner, 128, out var ownerReason))
            throw new SyncException($"Loader package owner '{owner}' is unsafe: {ownerReason}");
        if (!PathSafety.TryFileStem(name, 128, out var reason))
            throw new SyncException($"Loader package name '{name}' is unsafe: {reason}");
        using var client = new ThunderstoreClient(ThunderstoreCommunity.Default("ecosystem", UserAgent));
        ThunderstorePackageVersion version;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                version = await client.GetLatestAsync(owner, name, ct).ConfigureAwait(false);
                break;
            }
            catch (ThunderstoreRateLimitedException) when (attempt < 6)
            {
                await Task.Delay(TimeSpan.FromSeconds(5 * attempt), ct).ConfigureAwait(false);
            }
            catch (ThunderstoreException exception)
            {
                throw new SyncException($"loader '{packageId}': {exception.Message}", exception);
            }
        }
        if (!GamePack.IsVersion(version.Version))
            throw new SyncException($"loader '{packageId}' version '{version.Version}' is unsafe.");
        var cacheDirectory = CacheDirectory();
        if (Directory.Exists(cacheDirectory)
            && new DirectoryInfo(cacheDirectory).LinkTarget is not null)
        {
            throw new SyncException(
                $"loader cache '{cacheDirectory}' is a link; refusing to trust it.");
        }
        Directory.CreateDirectory(cacheDirectory);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(
                cacheDirectory,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var cache = Path.Combine(cacheDirectory, $"{owner}-{name}-{version.Version}.zip");
        var cached = await TryReadCacheAsync(cache, expectedSha256, ct).ConfigureAwait(false);
        byte[] bytes;
        string sha256;
        if (cached is { } hit)
        {
            bytes = hit.Bytes;
            sha256 = hit.Sha256;
        }
        else
        {
            ThunderstoreDownload download;
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    download = await client.DownloadAsync(version, ct).ConfigureAwait(false);
                    break;
                }
                catch (ThunderstoreRateLimitedException) when (attempt < 6)
                {
                    await Task.Delay(TimeSpan.FromSeconds(5 * attempt), ct).ConfigureAwait(false);
                }
                catch (ThunderstoreException exception)
                {
                    throw new SyncException($"loader '{packageId}': {exception.Message}", exception);
                }
            }
            bytes = download.Bytes;
            sha256 = download.Sha256;
            await AtomicFile.WriteAsync(
                cache,
                bytes,
                OperatingSystem.IsWindows()
                    ? null
                    : UnixFileMode.UserRead | UnixFileMode.UserWrite,
                ct).ConfigureAwait(false);
        }

        var hint = string.IsNullOrWhiteSpace(rootFolderHint) ? null : rootFolderHint;
        if (HasPreloader(bytes, GeneratorProviders.Families.Require("melonloader.loader").Preloader))
            return ResolveArchive(
                packageId, owner, name, version.Version, sha256, bytes, hint,
                GeneratorProviders.Families.Require("melonloader.loader"));
        var isV6 = HasPreloader(bytes, GeneratorProviders.Families.Require("bepinex6.loader").Preloader);
        var isV5 = HasPreloader(bytes, GeneratorProviders.Families.Require("bepinex5.loader").Preloader);
        if (!isV5 && !isV6)
        {
            return Unsupported(
                packageId, owner, name, version.Version, sha256,
                ObservedRoot(bytes) ?? hint ?? "loader",
                PackageCatalogGame.ReasonLoaderVersion);
        }
        var loaderFamily = isV6 ? GeneratorProviders.Families.Require("bepinex6.loader") : GeneratorProviders.Families.Require("bepinex5.loader");
        return ResolveArchive(
            packageId, owner, name, version.Version, sha256, bytes, hint, loaderFamily);
    }

    private static LoaderPin ResolveArchive(
        string packageId,
        string owner,
        string name,
        string version,
        string sha256,
        byte[] bytes,
        string? hint,
        LoaderFamily family)
    {
        LoaderArchiveContent content;
        try
        {
            content = LoaderArchive.Read(bytes, family.Preloader, hint);
        }
        catch (InvalidDataException)
        {
            return Unsupported(
                packageId, owner, name, version, sha256,
                ObservedRoot(bytes) ?? hint ?? "loader",
                PackageCatalogGame.ReasonLoaderLayout);
        }
        if (content.TopLevelFiles.Any(path =>
                path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)))
        {
            return Unsupported(
                packageId, owner, name, version, sha256,
                content.RootFolder,
                PackageCatalogGame.ReasonLoaderLayout);
        }
        var extraRoots = content.AllowedPaths
            .Where(path => path.Contains('/', StringComparison.Ordinal))
            .Select(path => path.Split('/', 2)[0])
            .Distinct(StringComparer.Ordinal)
            .Where(root => !family.BaseRoots.Contains(root, StringComparer.Ordinal))
            .Order(StringComparer.Ordinal)
            .ToArray();
        if (extraRoots.Any(root => !PackLoader.IsExtraRoot(root)))
        {
            return Unsupported(
                packageId, owner, name, version, sha256,
                content.RootFolder,
                PackageCatalogGame.ReasonLoaderLayout);
        }
        return new LoaderPin
        {
            PackageId = packageId,
            Owner = owner,
            Name = name,
            Version = version,
            Sha256 = sha256,
            RootFolder = content.RootFolder,
            Primitive = family.Primitive,
            Preloader = family.Preloader,
            ExtraRoots = extraRoots,
            TopLevelFiles = content.TopLevelFiles,
            AllowedPaths = content.AllowedPaths,
        };
    }

    private static async Task<(byte[] Bytes, string Sha256)?> TryReadCacheAsync(
        string path,
        string? expectedSha256,
        CancellationToken ct)
    {
        if (expectedSha256 is null || !File.Exists(path) || IsLink(path))
            return null;
        var bytes = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
        var sha256 = Json.Sha256(bytes);
        return string.Equals(sha256, expectedSha256, StringComparison.Ordinal)
            ? (bytes, sha256)
            : null;
    }

    private static string CacheDirectory()
    {
        var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(root))
            root = Path.GetTempPath();
        return Path.Combine(root, "rook-ecosystem-sync-cache");
    }

    private static bool IsLink(string path) =>
        (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0
        || new FileInfo(path).LinkTarget is not null;

    private static LoaderPin Unsupported(
        string packageId,
        string owner,
        string name,
        string version,
        string sha256,
        string rootFolder,
        string reason) => new()
    {
        PackageId = packageId,
        Owner = owner,
        Name = name,
        Version = version,
        Sha256 = sha256,
        RootFolder = rootFolder,
        Status = LoaderPin.StatusUnsupported,
        Reason = reason,
    };

    private static bool HasPreloader(byte[] zip, string path)
    {
        try
        {
            return Archives.ReadAll(zip).Any(entry => !entry.IsDirectory
                && entry.Path.EndsWith(path, StringComparison.Ordinal));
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

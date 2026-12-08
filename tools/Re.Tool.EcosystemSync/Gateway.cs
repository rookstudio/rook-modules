using System.Net;
using System.Text.Json;
using Re.GameFamilies.BepInEx;
using Re.GameFamilies.Thunderstore;
using Re.GameKit;
using Re.Module.Recipes;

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
        CancellationToken ct)
    {
        var (owner, name) = SnapshotDocument.SplitPackageId(packageId);
        if (owner.Length == 0 || name.Length == 0)
            throw new SyncException($"Loader package '{packageId}' is not Owner-Name.");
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
        var cache = Path.Combine(
            Path.GetTempPath(), "rook-ecosystem-sync-cache",
            $"{packageId}-{version.Version}.zip");
        byte[] bytes;
        string sha256;
        if (File.Exists(cache))
        {
            bytes = await File.ReadAllBytesAsync(cache, ct).ConfigureAwait(false);
            sha256 = Json.Sha256(bytes);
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
            Directory.CreateDirectory(Path.GetDirectoryName(cache)!);
            await File.WriteAllBytesAsync(cache, bytes, ct).ConfigureAwait(false);
        }

        var hint = string.IsNullOrWhiteSpace(rootFolderHint) ? null : rootFolderHint;
        const string melonPreloader = "MelonLoader/net6/MelonLoader.dll";
        if (HasPreloader(bytes, melonPreloader))
            return ResolveMelonLoader(packageId, owner, name, version.Version, sha256, bytes, hint);
        var isV6 = HasPreloader(bytes, "BepInEx/core/BepInEx.Preloader.Core.dll");
        var isV5 = HasPreloader(bytes, "BepInEx/core/BepInEx.Preloader.dll");
        if (!isV5 && !isV6)
        {
            return Unsupported(
                packageId, owner, name, version.Version, sha256,
                ObservedRoot(bytes) ?? hint ?? "loader",
                ThunderstoreCatalogGame.ReasonLoaderVersion);
        }
        var primitive = isV6 ? "bepinex6.loader" : "bepinex5.loader";
        var preloader = isV6
            ? "BepInEx/core/BepInEx.Preloader.Core.dll"
            : "BepInEx/core/BepInEx.Preloader.dll";
        BepInExLoaderArchiveContent content;
        try
        {
            content = BepInExLoaderArchive.Read(bytes, hint, preloader);
        }
        catch (InvalidDataException)
        {
            return Unsupported(
                packageId, owner, name, version.Version, sha256,
                ObservedRoot(bytes) ?? hint ?? "loader",
                ThunderstoreCatalogGame.ReasonLoaderLayout);
        }
        if (content.TopLevelFiles.Any(path =>
                path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)))
        {
            return Unsupported(
                packageId, owner, name, version.Version, sha256,
                content.RootFolder,
                ThunderstoreCatalogGame.ReasonLoaderLayout);
        }
        var baseRoots = PackLoader.LoaderBaseRoots(primitive)!;
        var extraRoots = content.AllowedPaths
            .Where(path => path.Contains('/', StringComparison.Ordinal))
            .Select(path => path.Split('/', 2)[0])
            .Distinct(StringComparer.Ordinal)
            .Where(root => !baseRoots.Contains(root, StringComparer.Ordinal))
            .Order(StringComparer.Ordinal)
            .ToArray();
        if (extraRoots.Any(root => !PackLoader.IsExtraRoot(root)))
        {
            return Unsupported(
                packageId, owner, name, version.Version, sha256,
                content.RootFolder,
                ThunderstoreCatalogGame.ReasonLoaderLayout);
        }
        return new LoaderPin
        {
            PackageId = packageId,
            Owner = owner,
            Name = name,
            Version = version.Version,
            Sha256 = sha256,
            RootFolder = content.RootFolder,
            Unwrapped = content.RootFolder.Length == 0,
            Primitive = primitive,
            Preloader = preloader,
            ExtraRoots = extraRoots,
            TopLevelFiles = content.TopLevelFiles,
            AllowedPaths = content.AllowedPaths,
        };
    }

    private static LoaderPin ResolveMelonLoader(
        string packageId,
        string owner,
        string name,
        string version,
        string sha256,
        byte[] bytes,
        string? hint)
    {
        const string preloader = "MelonLoader/net6/MelonLoader.dll";
        BepInExLoaderArchiveContent content;
        try
        {
            content = BepInExLoaderArchive.Read(bytes, hint, preloader);
        }
        catch (InvalidDataException)
        {
            return Unsupported(
                packageId, owner, name, version, sha256,
                ObservedRoot(bytes) ?? hint ?? "loader",
                ThunderstoreCatalogGame.ReasonLoaderLayout);
        }
        if (content.TopLevelFiles.Any(path =>
                path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)))
        {
            return Unsupported(
                packageId, owner, name, version, sha256,
                content.RootFolder,
                ThunderstoreCatalogGame.ReasonLoaderLayout);
        }
        var baseRoots = PackLoader.LoaderBaseRoots("melonloader.loader")!;
        var extraRoots = content.AllowedPaths
            .Where(path => path.Contains('/', StringComparison.Ordinal))
            .Select(path => path.Split('/', 2)[0])
            .Distinct(StringComparer.Ordinal)
            .Where(root => !baseRoots.Contains(root, StringComparer.Ordinal))
            .Order(StringComparer.Ordinal)
            .ToArray();
        if (extraRoots.Any(root => !PackLoader.IsExtraRoot(root)))
        {
            return Unsupported(
                packageId, owner, name, version, sha256,
                content.RootFolder,
                ThunderstoreCatalogGame.ReasonLoaderLayout);
        }
        return new LoaderPin
        {
            PackageId = packageId,
            Owner = owner,
            Name = name,
            Version = version,
            Sha256 = sha256,
            RootFolder = content.RootFolder,
            Unwrapped = content.RootFolder.Length == 0,
            Primitive = "melonloader.loader",
            Preloader = preloader,
            ExtraRoots = extraRoots,
            TopLevelFiles = content.TopLevelFiles,
            AllowedPaths = content.AllowedPaths,
        };
    }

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

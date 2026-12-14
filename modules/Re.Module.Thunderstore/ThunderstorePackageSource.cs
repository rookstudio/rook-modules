using Re.GameFamilies.Content;
using Re.GameFamilies.Thunderstore;

namespace Re.Module.Thunderstore;

/// <summary>The Thunderstore source family behind the neutral package-source contract. It owns the
/// package grammar, the community endpoint, the exact dependency resolver and verified bytes; a
/// consumer sees only the contract.</summary>
public sealed class ThunderstorePackageSourceProvider : IPackageSourceProvider
{
    private readonly PackageGameCatalog? _catalog;
    private readonly Lazy<PackageGameCatalog>? _embeddedCatalog;

    /// <summary>The one Thunderstore descriptor the generator and the module share.</summary>
    public static PackageSourceDescriptor DefaultDescriptor { get; } = new(
        "thunderstore",
        "thunderstore.source",
        "thunderstore-ecosystem",
        "Thunderstore",
        "Package metadata and verified archives",
        "https://thunderstore.io",
        "thunderstore-catalog",
        [
            new("thunderstore", "https://thunderstore.io", "Resolve the exact package versions."),
            new("cdn", "https://ccdn.thunderstore.io", "Download the exact package archives."),
            new("cdn", "https://gcdn.thunderstore.io", "Download the exact package archives."),
        ]);

    /// <summary>Creates a provider with the embedded game catalog. Parsing is deferred until a
    /// surface asks for the catalog: registering the source must not pay for a document that
    /// only `recipe catalog` reads.</summary>
    public ThunderstorePackageSourceProvider()
    {
        Descriptor = DefaultDescriptor;
        _embeddedCatalog = new Lazy<PackageGameCatalog>(
            LoadEmbeddedCatalog, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <summary>Creates a provider with an explicit catalog, used by the generator and tests.</summary>
    public ThunderstorePackageSourceProvider(
        PackageSourceDescriptor descriptor,
        PackageGameCatalog catalog)
    {
        Descriptor = descriptor ?? throw new ArgumentNullException(nameof(descriptor));
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
    }

    /// <inheritdoc />
    public PackageSourceDescriptor Descriptor { get; }

    /// <inheritdoc />
    public PackageGameCatalog Catalog => _catalog ?? _embeddedCatalog!.Value;

    /// <inheritdoc />
    public IPackageSource? Open(string community)
    {
        if (string.IsNullOrWhiteSpace(community))
            return null;
        return new ThunderstorePackageSource(
            community.Trim(),
            new ThunderstoreClient(ThunderstoreCommunity.Default(community.Trim())),
            Descriptor);
    }

    /// <summary>Loads the catalog resource embedded in this module.</summary>
    public static PackageGameCatalog LoadEmbeddedCatalog() =>
        ThunderstoreCatalogResource.LoadEmbedded(typeof(ThunderstorePackageSourceProvider).Assembly);
}

/// <summary>One community adapter over the Thunderstore client and resolver.</summary>
public sealed class ThunderstorePackageSource : IPackageSource
{
    private readonly IThunderstoreClient _client;
    private readonly bool _ownsClient;

    /// <summary>Adapts one client to the neutral contract. The adapter owns the client.</summary>
    public ThunderstorePackageSource(
        string community,
        IThunderstoreClient client,
        PackageSourceDescriptor? descriptor = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(community);
        Community = community;
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _ownsClient = true;
        Descriptor = descriptor ?? ThunderstorePackageSourceProvider.DefaultDescriptor;
    }

    /// <inheritdoc />
    public PackageSourceDescriptor Descriptor { get; }

    /// <inheritdoc />
    public string Community { get; }

    /// <inheritdoc />
    public async Task<PackageSearchPage> SearchAsync(
        string query,
        int limit,
        CancellationToken ct)
    {
        var page = await _client.SearchAsync(query, limit, ct).ConfigureAwait(false);
        return new PackageSearchPage(
            page.Packages
                .Select(package => new PackageSummary(
                    package.Namespace,
                    package.Name,
                    package.Description,
                    package.DownloadCount,
                    package.LastUpdated,
                    package.Deprecated,
                    package.IconUrl))
                .ToArray(),
            page.TotalCount);
    }

    /// <inheritdoc />
    public async Task<PackageVersion> GetLatestAsync(
        string @namespace,
        string name,
        CancellationToken ct) =>
        Map(await _client.GetLatestAsync(@namespace, name, ct).ConfigureAwait(false));

    /// <inheritdoc />
    public async Task<PackageVersion> GetVersionAsync(
        string @namespace,
        string name,
        string version,
        CancellationToken ct) =>
        Map(await _client.GetVersionAsync(@namespace, name, version, ct).ConfigureAwait(false));

    /// <inheritdoc />
    public async Task<PackageDownload> DownloadAsync(
        PackageVersion version,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(version);
        var download = await _client.DownloadAsync(
                new ThunderstorePackageVersion(
                    version.Namespace,
                    version.Name,
                    version.Version,
                    version.Description,
                    version.DownloadUrl,
                    version.Dependencies.Select(dependency => dependency.Specification).ToArray(),
                    version.IconUrl),
                ct)
            .ConfigureAwait(false);
        return new PackageDownload(download.Bytes, download.Sha256, download.Size, download.SourceUrl);
    }

    /// <inheritdoc />
    public async Task<PackageResolution> ResolveAsync(
        IReadOnlyList<string> tokens,
        PackageIdentity loader,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        ArgumentNullException.ThrowIfNull(loader);
        var resolution = await new ThunderstoreResolver(_client, loader.Namespace, loader.Name)
            .ResolveAsync(tokens, ct)
            .ConfigureAwait(false);
        return new PackageResolution(
            resolution.Requested.Select(ToIdentity).ToArray(),
            resolution.Dependencies.Select(ToIdentity).ToArray(),
            resolution.Versions.Select(Map).ToArray(),
            resolution.LoaderRequirements
                .Select(requirement => new PackageDependency(
                    requirement.Version is null
                        ? requirement.Key
                        : $"{requirement.Key}@{requirement.Version}",
                    requirement.Namespace,
                    requirement.Name,
                    requirement.Version))
                .ToArray(),
            resolution.Warnings);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_ownsClient && _client is IDisposable disposable)
            disposable.Dispose();
    }

    private static PackageIdentity ToIdentity(ThunderstorePackageRef reference) =>
        new(reference.Namespace, reference.Name);

    private static PackageVersion Map(ThunderstorePackageVersion version) =>
        new(
            version.Namespace,
            version.Name,
            version.Version,
            version.Description,
            version.DownloadUrl,
            version.Dependencies.Select(PackageDependency.Parse).ToArray(),
            version.IconUrl);
}

/// <summary>The one catalog reader for the source module's embedded document.</summary>
internal static class ThunderstoreCatalogResource
{
    private const string ResourceSuffix = ".catalog.games.json";

    public static PackageGameCatalog LoadEmbedded(System.Reflection.Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        var descriptor = ThunderstorePackageSourceProvider.DefaultDescriptor;
        var name = assembly.GetManifestResourceNames()
            .FirstOrDefault(resource => resource.EndsWith(
                ResourceSuffix, StringComparison.Ordinal));
        if (name is null)
        {
            return PackageGameCatalog.Empty(
                "The embedded Thunderstore game catalog is missing.");
        }
        using var stream = assembly.GetManifestResourceStream(name);
        if (stream is null)
        {
            return PackageGameCatalog.Empty(
                $"The embedded Thunderstore game catalog '{name}' is unavailable.");
        }
        byte[] bytes;
        if (stream.CanSeek)
        {
            var remaining = stream.Length - stream.Position;
            if (remaining is >= 0 and <= int.MaxValue)
            {
                bytes = new byte[(int)remaining];
                stream.ReadExactly(bytes);
                return PackageGameCatalog.Parse(bytes, descriptor);
            }
        }
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        bytes = memory.ToArray();
        return PackageGameCatalog.Parse(bytes, descriptor);
    }
}

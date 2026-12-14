using Re.Product;

namespace Re.GameFamilies.Content;

/// <summary>One origin a source may be reached through. The prefix is the share grant a caller
/// asks for; the label is display text.</summary>
public sealed record PackageSourceOrigin(string Prefix, string BaseUri, string Label);

/// <summary>The compiled facts of one package source family. A pack names <see cref="Kind"/> and a
/// community value; the primitive is the pack-wide vocabulary token the pack requires. The
/// upstream source is the ecosystem revision label a pack pins.</summary>
public sealed record PackageSourceDescriptor(
    string Kind,
    string Primitive,
    string UpstreamSource,
    string DisplayName,
    string Description,
    string BaseUri,
    string CatalogKind,
    IReadOnlyList<PackageSourceOrigin> Origins)
{
    /// <summary>The content id prefix this source uses, including the trailing colon.</summary>
    public string PackageIdPrefix => Kind + ":";
}

/// <summary>One compiled package source family. A module contributes its providers; pack
/// validation and the runtime resolve a pack's source through the registry.</summary>
public interface IPackageSourceProvider
{
    /// <summary>The source family this provider contributes.</summary>
    PackageSourceDescriptor Descriptor { get; }

    /// <summary>The provider contract version this contribution was compiled against. The
    /// registry accepts only <see cref="PackageSourceRegistry.SupportedContractVersion"/>.</summary>
    int ContractVersion => PackageSourceRegistry.SupportedContractVersion;

    /// <summary>The game catalog this source publishes, independent of one community.</summary>
    PackageGameCatalog Catalog { get; }

    /// <summary>Opens the source for one community value, or null when the community is invalid
    /// for this source.</summary>
    IPackageSource? Open(string community);
}

/// <summary>One community's package source: search, latest and exact metadata, one exact
/// dependency resolution, and verified package bytes. Implementations own their transport; a
/// caller never names the source implementation.</summary>
public interface IPackageSource : IDisposable
{
    /// <summary>The source family facts.</summary>
    PackageSourceDescriptor Descriptor { get; }

    /// <summary>The community value this source is bound to.</summary>
    string Community { get; }

    /// <summary>Searches the community, newest first; the limit is clamped by the source.</summary>
    Task<PackageSearchPage> SearchAsync(string query, int limit, CancellationToken ct);

    /// <summary>Reads the latest version of one package.</summary>
    Task<PackageVersion> GetLatestAsync(string @namespace, string name, CancellationToken ct);

    /// <summary>Reads one exact package version.</summary>
    Task<PackageVersion> GetVersionAsync(
        string @namespace,
        string name,
        string version,
        CancellationToken ct);

    /// <summary>Downloads and verifies one exact package version's archive.</summary>
    Task<PackageDownload> DownloadAsync(PackageVersion version, CancellationToken ct);

    /// <summary>Resolves request tokens and their exact dependency closure. The loader identity
    /// is kept apart so the runtime installs it through its own primitive.</summary>
    Task<PackageResolution> ResolveAsync(
        IReadOnlyList<string> tokens,
        PackageIdentity loader,
        CancellationToken ct);
}

/// <summary>A package identity without a version.</summary>
public sealed record PackageIdentity(string Namespace, string Name)
{
    /// <summary>The canonical <c>Namespace/Name</c> key.</summary>
    public string Key => $"{Namespace}/{Name}";

    /// <summary>The canonical <c>Namespace-Name</c> full name.</summary>
    public string FullName => $"{Namespace}-{Name}";
}

/// <summary>One parsed package spelling. A version is optional for a latest request.</summary>
public sealed record PackageSpec(
    string Namespace,
    string Name,
    string? Version,
    string Raw)
{
    /// <summary>The canonical <c>Namespace/Name</c> key.</summary>
    public string Key => $"{Namespace}/{Name}";

    /// <summary>The canonical <c>Namespace-Name</c> full name.</summary>
    public string FullName => $"{Namespace}-{Name}";

    /// <summary>The package identity this spec names.</summary>
    public PackageIdentity Identity => new(Namespace, Name);

    /// <summary>The canonical <c>Namespace/Name@version</c> request token.</summary>
    public string Token => Version is null ? Key : $"{Key}@{Version}";

    /// <summary>Parses one package spelling, or throws with an actionable diagnostic.</summary>
    public static PackageSpec Parse(string? text)
    {
        if (TryParse(text, out var spec))
            return spec;
        throw new FormatException(
            $"'{text}' is not a package. Use Namespace/Name, Namespace-Name, "
            + "or Namespace/Name@version.");
    }

    /// <summary>Tries to parse one package spelling without a search fallback.</summary>
    public static bool TryParse(string? text, out PackageSpec spec)
    {
        spec = null!;
        if (string.IsNullOrWhiteSpace(text))
            return false;
        var raw = text.Trim();
        if (raw.Contains('\\') || raw.Contains('\0'))
            return false;
        if (raw.Contains("..", StringComparison.Ordinal) || raw.StartsWith('/'))
            return false;

        var at = raw.IndexOf('@', StringComparison.Ordinal);
        if (at >= 0)
        {
            if (raw.IndexOf('@', at + 1) >= 0)
                return false;
            var version = raw[(at + 1)..];
            var left = raw[..at];
            var parts = left.Split('/');
            if (parts.Length != 2
                || !IsToken(parts[0])
                || !IsName(parts[1])
                || !IsVersion(version))
            {
                return false;
            }
            spec = new PackageSpec(parts[0], parts[1], version, raw);
            return true;
        }

        if (raw.Contains('/', StringComparison.Ordinal))
        {
            var parts = raw.Split('/');
            if (parts.Length != 2 || !IsToken(parts[0]) || !IsName(parts[1]))
                return false;
            spec = new PackageSpec(parts[0], parts[1], null, raw);
            return true;
        }

        var chunks = raw.Split('-');
        if (chunks.Length < 2 || !IsToken(chunks[0]))
            return false;

        string? packageVersion = null;
        var nameEnd = chunks.Length;
        if (chunks.Length >= 3 && IsVersion(chunks[^1]))
        {
            packageVersion = chunks[^1];
            nameEnd = chunks.Length - 1;
        }
        var name = string.Join('-', chunks[1..nameEnd]);
        if (!IsName(name))
            return false;
        spec = new PackageSpec(chunks[0], name, packageVersion, raw);
        return true;
    }

    private static bool IsToken(string value) =>
        value.Length > 0
        && value.All(character =>
            char.IsAsciiLetterOrDigit(character) || character is '_' or '.');

    private static bool IsName(string value) =>
        value.Length > 0
        && value.All(character =>
            char.IsAsciiLetterOrDigit(character) || character is '_' or '.' or '-');

    private static bool IsVersion(string value)
    {
        if (value.Length == 0)
            return false;
        var dot = false;
        foreach (var character in value)
        {
            if (character == '.')
            {
                if (dot)
                    return false;
                dot = true;
                continue;
            }
            if (!char.IsAsciiDigit(character))
                return false;
            dot = false;
        }
        return !dot;
    }
}

/// <summary>A source-neutral search hit.</summary>
public sealed record PackageSummary(
    string Namespace,
    string Name,
    string? Description,
    long DownloadCount,
    DateTimeOffset? LastUpdated,
    bool Deprecated,
    string? IconUrl)
{
    /// <summary>The canonical <c>Namespace-Name</c> full name.</summary>
    public string FullName => $"{Namespace}-{Name}";

    /// <summary>The canonical <c>Namespace/Name</c> lookup key.</summary>
    public string Key => $"{Namespace}/{Name}";
}

/// <summary>One page of search results.</summary>
public sealed record PackageSearchPage(
    IReadOnlyList<PackageSummary> Packages,
    int TotalCount);

/// <summary>One dependency exactly as the source metadata carries it, with the parsed identity
/// when the spelling is understood.</summary>
public sealed record PackageDependency(string Specification, string? Namespace, string? Name, string? Version)
{
    /// <summary>The canonical <c>Namespace/Name</c> key when parsed.</summary>
    public string? Key => Namespace is null || Name is null ? null : $"{Namespace}/{Name}";

    /// <summary>Parses one dependency specification.</summary>
    public static PackageDependency Parse(string specification) =>
        PackageSpec.TryParse(specification, out var spec)
            ? new PackageDependency(specification, spec.Namespace, spec.Name, spec.Version)
            : new PackageDependency(specification, null, null, null);
}

/// <summary>One exact package version, its archive URL and its dependencies.</summary>
public sealed record PackageVersion(
    string Namespace,
    string Name,
    string Version,
    string? Description,
    string DownloadUrl,
    IReadOnlyList<PackageDependency> Dependencies,
    string? IconUrl)
{
    /// <summary>The canonical <c>Namespace-Name</c> full name.</summary>
    public string FullName => $"{Namespace}-{Name}";

    /// <summary>The canonical <c>Namespace-Name-Version</c> identity.</summary>
    public string FullVersion => $"{FullName}-{Version}";

    /// <summary>The canonical <c>Namespace/Name</c> lookup key.</summary>
    public string Key => $"{Namespace}/{Name}";

    /// <summary>The package identity without a version.</summary>
    public PackageIdentity Identity => new(Namespace, Name);
}

/// <summary>The exact dependency closure of a set of requested packages. Loader requirements are
/// kept apart so a caller installs the loader through its own primitive.</summary>
public sealed record PackageResolution(
    IReadOnlyList<PackageIdentity> Requested,
    IReadOnlyList<PackageIdentity> Dependencies,
    IReadOnlyList<PackageVersion> Versions,
    IReadOnlyList<PackageDependency> LoaderRequirements,
    IReadOnlyList<string> Warnings);

/// <summary>Verified package bytes, their lower-case SHA-256, size and final URL.</summary>
public sealed record PackageDownload(
    byte[] Bytes,
    string Sha256,
    long Size,
    string SourceUrl);

/// <summary>One package-source provider refused before registration because its contract is not
/// the one this registry implements.</summary>
public sealed record PackageSourceRejection(
    string Owner,
    string Kind,
    int ExpectedContractVersion,
    int ActualContractVersion);

/// <summary>The registered package-source providers. Registration is keyed by source kind, so a
/// duplicate is refused before it can shadow another source, and both owner and conflict
/// diagnostics stay visible.</summary>
public sealed class PackageSourceRegistry
{
    /// <summary>The only provider contract this registry reads. A provider compiled against a
    /// different version is refused rather than partially interpreted.</summary>
    public const int SupportedContractVersion = 1;

    private readonly ProviderRegistry<string, IPackageSourceProvider> _providers =
        new(StringComparer.Ordinal, ProviderConflictPolicy.FirstWins);
    private readonly Dictionary<string, ProviderRegistration<string, IPackageSourceProvider>>
        _handles = new(StringComparer.Ordinal);
    private readonly List<PackageSourceRejection> _rejections = [];
    private readonly Lock _cacheGate = new();
    private long _snapshotRevision = -1;
    private IReadOnlyList<ProviderEntry<string, IPackageSourceProvider>> _entriesSnapshot =
        Array.Empty<ProviderEntry<string, IPackageSourceProvider>>();
    private IReadOnlyList<PackageSourceDescriptor> _descriptorsSnapshot =
        Array.Empty<PackageSourceDescriptor>();
    private long _catalogRevision = -1;
    private IReadOnlyList<PackageGameCatalog> _catalogsSnapshot = Array.Empty<PackageGameCatalog>();
    private IReadOnlyList<PackageSourceRejection>? _rejectionsSnapshot;

    /// <summary>Creates an empty registry. A composition fills it from providers.</summary>
    public PackageSourceRegistry()
    {
    }

    /// <summary>Every registered provider, ordered by priority and declaration order.</summary>
    public IReadOnlyList<ProviderEntry<string, IPackageSourceProvider>> Entries =>
        Snapshot().Entries;

    /// <summary>Duplicate decisions that were kept rather than thrown.</summary>
    public IReadOnlyList<ProviderConflict<string>> Conflicts => _providers.Conflicts;

    /// <summary>Providers refused before registration because their contract is not the one this
    /// registry implements.</summary>
    public IReadOnlyList<PackageSourceRejection> Rejections
    {
        get
        {
            lock (_cacheGate)
                return _rejectionsSnapshot ??= Array.AsReadOnly(_rejections.ToArray());
        }
    }

    /// <summary>Every registered descriptor in registration order.</summary>
    public IReadOnlyList<PackageSourceDescriptor> Descriptors => Snapshot().Descriptors;

    /// <summary>Every registered catalog, for the neutral game catalog view.</summary>
    public IReadOnlyList<PackageGameCatalog> Catalogs
    {
        get
        {
            var snapshot = Snapshot();
            lock (_cacheGate)
            {
                if (_catalogRevision == snapshot.Revision)
                    return _catalogsSnapshot;
            }
            var catalogs = new PackageGameCatalog[snapshot.Entries.Count];
            for (var index = 0; index < catalogs.Length; index++)
                catalogs[index] = snapshot.Entries[index].Provider.Catalog;
            IReadOnlyList<PackageGameCatalog> readOnlyCatalogs = Array.AsReadOnly(catalogs);
            lock (_cacheGate)
            {
                if (snapshot.Revision > _catalogRevision)
                {
                    _catalogsSnapshot = readOnlyCatalogs;
                    _catalogRevision = snapshot.Revision;
                }
                return _catalogsSnapshot;
            }
        }
    }

    private (long Revision,
        IReadOnlyList<ProviderEntry<string, IPackageSourceProvider>> Entries,
        IReadOnlyList<PackageSourceDescriptor> Descriptors) Snapshot()
    {
        var revision = _providers.Revision;
        lock (_cacheGate)
        {
            if (_snapshotRevision == revision)
                return (revision, _entriesSnapshot, _descriptorsSnapshot);
        }
        var entries = _providers.Entries();
        var entryArray = entries as ProviderEntry<string, IPackageSourceProvider>[]
            ?? entries.ToArray();
        var descriptors = new PackageSourceDescriptor[entryArray.Length];
        for (var index = 0; index < descriptors.Length; index++)
            descriptors[index] = entryArray[index].Provider.Descriptor;
        IReadOnlyList<ProviderEntry<string, IPackageSourceProvider>> readOnlyEntries =
            Array.AsReadOnly(entryArray);
        IReadOnlyList<PackageSourceDescriptor> readOnlyDescriptors =
            Array.AsReadOnly(descriptors);
        lock (_cacheGate)
        {
            if (revision > _snapshotRevision)
            {
                _entriesSnapshot = readOnlyEntries;
                _descriptorsSnapshot = readOnlyDescriptors;
                _snapshotRevision = revision;
            }
            return (_snapshotRevision, _entriesSnapshot, _descriptorsSnapshot);
        }
    }

    /// <summary>Registers one provider. False when another provider owns its kind.</summary>
    public bool Register(IPackageSourceProvider provider, string? owner = null)
    {
        ArgumentNullException.ThrowIfNull(provider);
        var descriptor = provider.Descriptor
            ?? throw new ArgumentException("A package source provider needs a descriptor.", nameof(provider));
        ArgumentException.ThrowIfNullOrWhiteSpace(descriptor.Kind);
        if (provider.ContractVersion != SupportedContractVersion)
        {
            lock (_cacheGate)
            {
                _rejections.Add(new PackageSourceRejection(
                    owner ?? "host",
                    descriptor.Kind,
                    SupportedContractVersion,
                    provider.ContractVersion));
                _rejectionsSnapshot = null;
            }
            return false;
        }
        var registration = _providers.Register(
            descriptor.Kind,
            provider,
            new ProviderMetadata(
                Contract: "package-source",
                ContractVersion: SupportedContractVersion,
                Description: descriptor.DisplayName),
            owner);
        if (!registration.IsActive)
            return false;
        _handles[descriptor.Kind] = registration;
        return true;
    }

    /// <summary>Registers every provider from one family.</summary>
    public static PackageSourceRegistry FromProviders(
        string? owner,
        params IPackageSourceProvider[] providers)
    {
        ArgumentNullException.ThrowIfNull(providers);
        var registry = new PackageSourceRegistry();
        foreach (var provider in providers)
            registry.Register(provider, owner);
        return registry;
    }

    /// <summary>Removes one provider by source kind. False when no provider owns it. The module
    /// generation still owns disposal of a provider it registered through another handle.</summary>
    public bool Remove(string kind)
    {
        if (string.IsNullOrWhiteSpace(kind))
            return false;
        if (!_handles.Remove(kind, out var handle))
            return false;
        handle.Dispose();
        return true;
    }

    /// <summary>Finds one provider by source kind, or null.</summary>
    public IPackageSourceProvider? FindProvider(string? kind) =>
        string.IsNullOrWhiteSpace(kind) ? null : _providers.Find(kind);

    /// <summary>Finds one descriptor by source kind, or null.</summary>
    public PackageSourceDescriptor? FindDescriptor(string? kind) =>
        FindProvider(kind)?.Descriptor;

    /// <summary>Finds one provider or throws a stable diagnostic.</summary>
    public IPackageSourceProvider RequireProvider(string kind) =>
        FindProvider(kind)
        ?? throw new InvalidOperationException(
            $"Package source '{kind}' is not part of a registered source family.");

    /// <summary>Opens one community through its source kind, or null when either is absent.</summary>
    public IPackageSource? Open(string? kind, string? community)
    {
        if (FindProvider(kind) is not { } provider)
            return null;
        return string.IsNullOrWhiteSpace(community) ? null : provider.Open(community);
    }
}

using Re.GameFamilies.BepInEx;
using Re.GameFamilies.Thunderstore;
using Re.GameKit;
using Re.Module.Recipes;

namespace Re.Tool.EcosystemSync;

/// <summary>The loader package pins. A pin is refreshed deliberately; a pack never resolves
/// "latest" at runtime.</summary>
internal sealed record LoaderDocument
{
    public const int SupportedSchema = 1;

    public int Schema { get; init; }
    public IReadOnlyList<LoaderPin>? Packages { get; init; }

    public LoaderPin? Find(string? packageId) =>
        PackageId(packageId) is { } id
            ? Packages?.FirstOrDefault(pin =>
                string.Equals(pin.PackageId, id, StringComparison.Ordinal))
            : null;

    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (Schema != SupportedSchema)
            errors.Add($"loaders schema {Schema} is not {SupportedSchema}");
        if (Packages is null || Packages.Count == 0)
        {
            errors.Add("loaders is empty");
            return errors;
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? previous = null;
        foreach (var pin in Packages)
        {
            if (pin is null)
            {
                errors.Add("loaders contains a null entry");
                continue;
            }
            errors.AddRange(pin.Validate());
            if (!seen.Add(pin.PackageId))
                errors.Add($"loader '{pin.PackageId}' is listed more than once");
            if (previous is not null && string.CompareOrdinal(previous, pin.PackageId) > 0)
                errors.Add($"loaders are not sorted at '{pin.PackageId}'");
            previous = pin.PackageId;
        }
        return errors;
    }

    internal static string? PackageId(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

internal sealed record LoaderPin
{
    /// <summary>A pin whose archive this family can install.</summary>
    public const string StatusSupported = "supported";

    /// <summary>A pin recorded so a known-incompatible loader is not re-downloaded each sync.</summary>
    public const string StatusUnsupported = "unsupported";

    public string PackageId { get; init; } = string.Empty;
    public string Owner { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string Version { get; init; } = string.Empty;
    public string Sha256 { get; init; } = string.Empty;
    public string RootFolder { get; init; } = string.Empty;
    public bool Unwrapped { get; init; }
    public string Primitive { get; init; } = string.Empty;
    public string Preloader { get; init; } = string.Empty;
    public IReadOnlyList<string> ExtraRoots { get; init; } = [];
    public string Status { get; init; } = StatusSupported;
    public string? Reason { get; init; }
    public IReadOnlyList<string> TopLevelFiles { get; init; } = [];
    public IReadOnlyList<string> AllowedPaths { get; init; } = [];

    public bool IsSupported =>
        string.Equals(Status, StatusSupported, StringComparison.Ordinal);

    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        var (owner, name) = SnapshotDocument.SplitPackageId(PackageId);
        if (owner.Length == 0 || name.Length == 0)
            errors.Add($"packageId '{PackageId}' is not Owner-Name");
        if (Owner != owner || Name != name)
            errors.Add($"packageId '{PackageId}' disagrees with owner/name");
        if (!GamePack.IsVersion(Version))
            errors.Add($"version '{Version}' is not semantic version text");
        if (Sha256.Length != 64
            || !Sha256.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f'))
        {
            errors.Add("sha256 is not lower-case SHA-256");
        }
        if (Unwrapped && RootFolder.Length > 0)
            errors.Add("an unwrapped pin must not name a root folder");
        if (!Unwrapped && !PathSafety.TryFileStem(RootFolder, 128, out _))
            errors.Add($"rootFolder '{RootFolder}' is not a single path token");
        if (!string.Equals(Status, StatusSupported, StringComparison.Ordinal)
            && !string.Equals(Status, StatusUnsupported, StringComparison.Ordinal))
            errors.Add($"status '{Status}' is not supported or unsupported");
        if (IsSupported && (AllowedPaths.Count == 0 || TopLevelFiles.Count == 0))
            errors.Add("a supported pin needs allowedPaths and topLevelFiles");
        if (!IsSupported && string.IsNullOrWhiteSpace(Reason))
            errors.Add("an unsupported pin needs a reason");
        var baseRoots = PackLoader.LoaderBaseRoots(Primitive);
        if (IsSupported)
        {
            if (baseRoots is null)
                errors.Add($"loader primitive '{Primitive}' is not supported");
            var expectedPreloader = PackLoader.LoaderPreloader(Primitive);
            if (!string.Equals(Preloader, expectedPreloader, StringComparison.Ordinal))
                errors.Add($"preloader '{Preloader}' is not '{expectedPreloader}' for {Primitive}");
        }
        var extraRoots = new HashSet<string>(StringComparer.Ordinal);
        string? previousRoot = null;
        foreach (var root in ExtraRoots)
        {
            if (!PackLoader.IsExtraRoot(root))
            {
                errors.Add($"extra root '{root}' is not reviewed");
                continue;
            }
            if (!extraRoots.Add(root))
                errors.Add($"extra root '{root}' is duplicated");
            if (previousRoot is not null && string.CompareOrdinal(previousRoot, root) > 0)
                errors.Add($"extraRoots are not sorted at '{root}'");
            previousRoot = root;
            if (baseRoots?.Contains(root, StringComparer.Ordinal) == true)
                errors.Add($"extra root '{root}' is already a base root");
        }

        var allowed = new HashSet<string>(StringComparer.Ordinal);
        string? previous = null;
        foreach (var path in AllowedPaths)
        {
            if (path is null || !PathSafety.TryRelative(path, out var normalized)
                || !string.Equals(normalized, path, StringComparison.Ordinal)
                || path.Contains('\\', StringComparison.Ordinal))
            {
                errors.Add($"allowed path '{path}' is not a normalized relative path");
                continue;
            }
            if (!allowed.Add(path))
                errors.Add($"allowed path '{path}' is duplicated");
            if (IsSupported
                && path.Contains('/', StringComparison.Ordinal)
                && !UnderRoot(path, baseRoots)
                && !UnderRoot(path, extraRoots))
            {
                errors.Add($"loader path '{path}' is outside the declared loader roots");
            }
            if (previous is not null && string.CompareOrdinal(previous, path) > 0)
                errors.Add($"allowedPaths are not sorted at '{path}'");
            previous = path;
        }
        if (IsSupported && allowed.Count > 0
            && !allowed.Contains(Preloader, StringComparer.Ordinal))
        {
            errors.Add($"allowedPaths lacks the preloader '{Preloader}'");
        }

        var top = new HashSet<string>(StringComparer.Ordinal);
        previous = null;
        foreach (var path in TopLevelFiles)
        {
            if (path is null || !PathSafety.TryFileStem(path, 128, out _))
            {
                errors.Add($"top-level file '{path}' is not a basename");
                continue;
            }
            if (!top.Add(path))
                errors.Add($"top-level file '{path}' is duplicated");
            if (!allowed.Contains(path))
                errors.Add($"top-level file '{path}' is not in allowedPaths");
            if (path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                errors.Add($"top-level file '{path}' is an executable");
            if (previous is not null && string.CompareOrdinal(previous, path) > 0)
                errors.Add($"topLevelFiles are not sorted at '{path}'");
            previous = path;
        }
        return errors;
    }

    private static bool UnderRoot(string path, IEnumerable<string>? roots) =>
        roots is not null
        && roots.Any(root => path.StartsWith(root + "/", StringComparison.Ordinal));
}

/// <summary>Hand-maintained exceptions the generator is not allowed to guess: curated pack ids,
/// compiled-module exclusions, explicit loader packages and verified Unity storage anchors.</summary>
internal sealed record OverridesDocument
{
    public const int SupportedSchema = 1;

    public int Schema { get; init; }
    public IReadOnlyList<string>? Curated { get; init; }
    public IReadOnlyDictionary<string, string>? Exclude { get; init; }
    public IReadOnlyDictionary<string, string>? Loaders { get; init; }
    public IReadOnlyDictionary<string, StorageOverride>? Storage { get; init; }

    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (Schema != SupportedSchema)
            errors.Add($"overrides schema {Schema} is not {SupportedSchema}");

        var curated = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in Curated ?? [])
        {
            if (!IsId(id))
                errors.Add($"curated id '{id}' is not a lowercase token");
            if (!curated.Add(id))
                errors.Add($"curated lists '{id}' more than once");
        }

        foreach (var (id, reason) in Exclude ?? new Dictionary<string, string>())
        {
            if (!IsId(id))
                errors.Add($"exclude id '{id}' is not a lowercase token");
            if (reason is not (ThunderstoreCatalogGame.ReasonCompiledModule or "retired"))
                errors.Add($"exclude reason '{reason}' for '{id}' is not known");
        }

        foreach (var (id, packageId) in Loaders ?? new Dictionary<string, string>())
        {
            if (!IsId(id))
                errors.Add($"loader override id '{id}' is not a lowercase token");
            var (owner, name) = SnapshotDocument.SplitPackageId(packageId);
            if (owner.Length == 0 || name.Length == 0)
                errors.Add($"loader override '{id}' is not Owner-Name");
        }

        foreach (var (id, storage) in Storage ?? new Dictionary<string, StorageOverride>())
        {
            if (!IsId(id))
                errors.Add($"storage override id '{id}' is not a lowercase token");
            if (storage is null
                || !PathSafety.TryFileStem(storage.Company, 128, out _)
                || !PathSafety.TryFileStem(storage.Product, 128, out _))
            {
                errors.Add($"storage override '{id}' needs single-token company/product");
            }
        }
        return errors;
    }

    private static bool IsId(string? value) =>
        value is not null && GamePack.IsSlug(value);
}

internal sealed record StorageOverride
{
    public string Company { get; init; } = string.Empty;
    public string Product { get; init; } = string.Empty;
}

/// <summary>Per-pack version history. A pack version changes only when the pack's facts change;
/// an unrelated upstream revision does not churn 250 identities.</summary>
internal sealed record StateDocument
{
    public const int SupportedSchema = 1;

    public int Schema { get; init; }
    public IReadOnlyDictionary<string, StateEntry>? Packs { get; init; }

    public StateEntry? Find(string id) =>
        Packs is not null && Packs.TryGetValue(id, out var entry) ? entry : null;

    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (Schema != SupportedSchema)
            errors.Add($"state schema {Schema} is not {SupportedSchema}");
        foreach (var (id, entry) in Packs ?? new Dictionary<string, StateEntry>())
        {
            if (!GamePack.IsSlug(id))
                errors.Add($"state id '{id}' is not a lowercase token");
            if (entry is null)
            {
                errors.Add($"state entry '{id}' is null");
                continue;
            }
            if (!GamePack.IsVersion(entry.Version))
                errors.Add($"state version '{entry.Version}' for '{id}' is not semantic version text");
            if (entry.Fingerprint.Length != 64
                || !entry.Fingerprint.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f'))
            {
                errors.Add($"state fingerprint for '{id}' is not lower-case SHA-256");
            }
            if (!SnapshotDocument.IsDate(entry.Revision))
                errors.Add($"state revision '{entry.Revision}' for '{id}' is not a UTC date");
        }
        return errors;
    }
}

internal sealed record StateEntry
{
    public string Version { get; init; } = string.Empty;
    public string Fingerprint { get; init; } = string.Empty;
    public string Revision { get; init; } = string.Empty;
}

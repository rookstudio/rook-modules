using Re.GameKit;
using Re.Product;

namespace Re.GameFamilies.Loaders;

/// <summary>The one descriptor of a loader family: the primitive, its preloader and owned
/// roots, the profile primitive/variant, the display label and the package mapper. Pack
/// validation, the runtime, the generator and the gateway all read these facts from here instead
/// of repeating switches.</summary>
public sealed record LoaderFamily(
    string Primitive,
    string Family,
    string ProfilePrimitive,
    string? ProfileVariant,
    string Label,
    string Preloader,
    IReadOnlyList<string> BaseRoots,
    IReadOnlyList<string> LogPaths,
    IReadOnlyList<string> ConfigRoots,
    Func<byte[], string, string, string, ICollection<string>, IReadOnlyList<PackageFile>> Map)
{
    /// <summary>The profile layout this family installs: recursive (0.7+) or classic. The runtime
    /// reads this instead of matching the variant text itself.</summary>
    public bool RecursiveProfile =>
        string.Equals(ProfileVariant, "recursive", StringComparison.Ordinal);

    /// <summary>An optional prefix regex a log line carries its level in, when the shared parser
    /// cannot read it. The named group <c>level</c> yields Fatal/Error/Warn/Warning/Info/Debug/
    /// Message.</summary>
    public string? LogLevelPattern { get; init; }

    /// <summary>The content directory under both the game and the profile; empty means the game
    /// or profile root itself. A family descriptor owns this shape; no consumer switches on the
    /// family name.</summary>
    public string ProfileContentRoot { get; init; } = string.Empty;

    /// <summary>The directories linked into the game for a content profile.</summary>
    public IReadOnlyList<string> ProfileContentDirectories { get; init; } = [];

    /// <summary>The loader configuration file a new profile copies, relative to the game and
    /// profile root. Empty when the family has no seed file.</summary>
    public string ConfigRelativePath { get; init; } = string.Empty;

    /// <summary>Compiled install rules for this family, tried by priority before the legacy
    /// <see cref="Map"/> fallback. A provider adds a new archive dialect or mod type here without
    /// changing Recipes; a pack never carries an install rule.</summary>
    public IReadOnlyList<LoaderInstallRule> InstallRules { get; init; } = [];

    /// <summary>Whether the family consumes an explicit profile load order. A surface must not
    /// pretend to order a family that does not declare this capability.</summary>
    public bool SupportsLoadOrder { get; init; }

    /// <summary>Whether profile activation overlays files instead of linking whole content
    /// directories. Set for a loader that ships built-in files under the same directories as user
    /// packages, so activation never hides the built-ins.</summary>
    public bool MergeProfileContent { get; init; }

    /// <summary>Writes loader-owned profile files derived from the profile document, such as a
    /// load-order file. The runtime applies these on create, activation and every profile write;
    /// a family with no derived file leaves this empty.</summary>
    public Func<ProfileDocument, IReadOnlyList<ProfileFileWrite>>? ActivationWrites { get; init; }

    /// <summary>Plans one package archive through the compiled rule chain, falling back to the
    /// legacy mapper. The returned plan is path-checked; a plan with choices and no files means
    /// the caller must answer them explicitly.</summary>
    /// <param name="zip">The exact package archive bytes.</param>
    /// <param name="packageNamespace">The package owner.</param>
    /// <param name="packageName">The package name.</param>
    /// <param name="version">The exact package version.</param>
    /// <param name="variant">The pack's profile variant.</param>
    /// <param name="choices">Explicit headless answers, or null when none are known.</param>
    /// <param name="warnings">Receives non-fatal mapping notes.</param>
    /// <param name="inventory">Optional read-only installed-file inventory for rules that resolve
    /// file dependencies. Null keeps those dependencies explicitly unresolved.</param>
    public LoaderInstallPlan PlanInstall(
        byte[] zip,
        string packageNamespace,
        string packageName,
        string version,
        string variant,
        IReadOnlyDictionary<string, string>? choices,
        ICollection<string> warnings,
        IInstalledFileInventory? inventory = null)
    {
        ArgumentNullException.ThrowIfNull(zip);
        ArgumentException.ThrowIfNullOrWhiteSpace(packageNamespace);
        ArgumentException.ThrowIfNullOrWhiteSpace(packageName);
        ArgumentNullException.ThrowIfNull(warnings);
        var request = new LoaderInstallRequest(
            packageNamespace,
            packageName,
            version ?? string.Empty,
            variant ?? string.Empty,
            choices ?? EmptyChoices)
        {
            Inventory = inventory,
        };
        foreach (var rule in InstallRules.OrderByDescending(rule => rule.Priority))
        {
            var proposed = rule.TryPlan(zip, request, warnings);
            if (proposed is null)
                continue;
            return ValidatePlan(proposed, rule, warnings);
        }

        var files = Map(zip, packageNamespace, packageName, variant ?? string.Empty, warnings);
        return ValidatePlan(
            new LoaderInstallPlan(
                Primitive,
                Primitive,
                files,
                [],
                []),
            null,
            warnings);
    }

    private static readonly IReadOnlyDictionary<string, string> EmptyChoices =
        new Dictionary<string, string>(StringComparer.Ordinal);

    private LoaderInstallPlan ValidatePlan(
        LoaderInstallPlan plan,
        LoaderInstallRule? rule,
        ICollection<string> warnings)
    {
        if (plan.Files is null || plan.Choices is null || plan.Warnings is null)
        {
            throw new LoaderInstallPlanException(
                LoaderInstallPlanException.InvalidPlan,
                $"Loader plan '{plan.RuleId}' is missing files, choices or warnings.");
        }
        if (plan.Files.Count > 0 && plan.Choices.Count > 0)
        {
            throw new LoaderInstallPlanException(
                LoaderInstallPlanException.InvalidPlan,
                $"Loader plan '{plan.RuleId}' returns files and unresolved choices together.");
        }
        foreach (var warning in plan.Warnings)
            warnings.Add(warning);
        if (plan.NeedsChoice)
        {
            return plan with
            {
                RuleId = string.IsNullOrWhiteSpace(plan.RuleId) ? rule?.Id ?? Primitive : plan.RuleId,
                ModType = string.IsNullOrWhiteSpace(plan.ModType) ? rule?.ModType ?? Primitive : plan.ModType,
            };
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new List<PackageFile>(plan.Files.Count);
        foreach (var file in plan.Files)
        {
            if (file is null || file.Content is null
                || !PathSafety.TryRelative(file.Path, out var normalized)
                || !string.Equals(normalized, file.Path, StringComparison.Ordinal)
                || file.Path.Contains('\\', StringComparison.Ordinal))
            {
                throw new LoaderInstallPlanException(
                    LoaderInstallPlanException.InvalidPlan,
                    $"Loader plan '{plan.RuleId}' contains an unsafe path '{file?.Path}'.");
            }
            if (!seen.Add(file.Path))
            {
                throw new LoaderInstallPlanException(
                    LoaderInstallPlanException.InvalidPlan,
                    $"Loader plan '{plan.RuleId}' writes '{file.Path}' more than once.");
            }
            files.Add(file);
        }
        return plan with
        {
            RuleId = string.IsNullOrWhiteSpace(plan.RuleId) ? rule?.Id ?? Primitive : plan.RuleId,
            ModType = string.IsNullOrWhiteSpace(plan.ModType) ? rule?.ModType ?? Primitive : plan.ModType,
            Files = files,
            Choices = [],
            Warnings = [],
        };
    }
}

/// <summary>One compiled loader-family contribution. A provider module assembles its descriptors
/// without pack data; pack validation and the runtime resolve primitives through the registry.</summary>
public interface ILoaderFamilyProvider
{
    /// <summary>The families this provider contributes.</summary>
    IReadOnlyList<LoaderFamily> Families { get; }

    /// <summary>The provider contract version this contribution was compiled against. The
    /// registry accepts only <see cref="LoaderFamilyRegistry.SupportedContractVersion"/>; a newer
    /// or older provider is rejected with a typed diagnostic instead of being half-read.</summary>
    int ContractVersion => LoaderFamilyRegistry.SupportedContractVersion;
}

/// <summary>One provider that was refused admission, with the exact contract mismatch.</summary>
public sealed record LoaderFamilyRejection(
    string Owner,
    string Primitive,
    int ExpectedContractVersion,
    int ActualContractVersion);

/// <summary>A keyed set of loader-family descriptors built from providers. Registration is by
/// primitive, so a duplicate is kept apart and both owner and conflict diagnostics stay visible.</summary>
public sealed class LoaderFamilyRegistry
{
    /// <summary>The only provider contract this registry reads. A provider compiled against a
    /// different version is refused rather than partially interpreted.</summary>
    public const int SupportedContractVersion = 1;

    private readonly ProviderRegistry<string, LoaderFamily> _families =
        new(StringComparer.Ordinal, ProviderConflictPolicy.FirstWins);
    private readonly Dictionary<string, ProviderRegistration<string, LoaderFamily>> _handles =
        new(StringComparer.Ordinal);
    private readonly List<LoaderFamilyRejection> _rejections = [];
    private readonly Lock _cacheGate = new();
    private long _snapshotRevision = -1;
    private IReadOnlyList<ProviderEntry<string, LoaderFamily>> _entriesSnapshot =
        Array.Empty<ProviderEntry<string, LoaderFamily>>();
    private IReadOnlyList<LoaderFamily> _allSnapshot = Array.Empty<LoaderFamily>();
    private IReadOnlyList<LoaderFamilyRejection>? _rejectionsSnapshot;

    /// <summary>Creates an empty registry. A composition fills it from providers.</summary>
    public LoaderFamilyRegistry()
    {
    }

    /// <summary>Registers an explicit sequence of families under one owner.</summary>
    public LoaderFamilyRegistry(
        IEnumerable<LoaderFamily> families,
        string? owner = null)
    {
        ArgumentNullException.ThrowIfNull(families);
        foreach (var family in families)
            Register(family, owner);
    }

    /// <summary>Registers every family one provider contributes.</summary>
    public LoaderFamilyRegistry(
        IEnumerable<ILoaderFamilyProvider> providers,
        string? owner = null)
    {
        ArgumentNullException.ThrowIfNull(providers);
        foreach (var provider in providers)
            Register(provider, owner);
    }

    /// <summary>Every registered family in registration order.</summary>
    public IReadOnlyList<LoaderFamily> All => Snapshot().All;

    /// <summary>Every registered entry with its owner and metadata.</summary>
    public IReadOnlyList<ProviderEntry<string, LoaderFamily>> Entries => Snapshot().Entries;

    /// <summary>Duplicate decisions that were kept rather than thrown.</summary>
    public IReadOnlyList<ProviderConflict<string>> Conflicts => _families.Conflicts;

    /// <summary>Providers refused before registration because their contract is not the one this
    /// registry implements.</summary>
    public IReadOnlyList<LoaderFamilyRejection> Rejections
    {
        get
        {
            lock (_cacheGate)
                return _rejectionsSnapshot ??= Array.AsReadOnly(_rejections.ToArray());
        }
    }

    private (IReadOnlyList<ProviderEntry<string, LoaderFamily>> Entries,
        IReadOnlyList<LoaderFamily> All) Snapshot()
    {
        var revision = _families.Revision;
        lock (_cacheGate)
        {
            if (_snapshotRevision == revision)
                return (_entriesSnapshot, _allSnapshot);
        }
        var entries = _families.Entries();
        var entryArray = entries as ProviderEntry<string, LoaderFamily>[] ?? entries.ToArray();
        var all = new LoaderFamily[entryArray.Length];
        for (var index = 0; index < all.Length; index++)
            all[index] = entryArray[index].Provider;
        IReadOnlyList<ProviderEntry<string, LoaderFamily>> readOnlyEntries =
            Array.AsReadOnly(entryArray);
        IReadOnlyList<LoaderFamily> readOnlyAll = Array.AsReadOnly(all);
        lock (_cacheGate)
        {
            if (revision > _snapshotRevision)
            {
                _entriesSnapshot = readOnlyEntries;
                _allSnapshot = readOnlyAll;
                _snapshotRevision = revision;
            }
            return (_entriesSnapshot, _allSnapshot);
        }
    }

    /// <summary>Builds a registry from providers.</summary>
    public static LoaderFamilyRegistry FromProviders(
        string? owner,
        params ILoaderFamilyProvider[] providers) =>
        new(providers, owner);

    /// <summary>Adds one family. False when its primitive is already registered.</summary>
    public bool Register(LoaderFamily family, string? owner = null)
    {
        ArgumentNullException.ThrowIfNull(family);
        ArgumentException.ThrowIfNullOrWhiteSpace(family.Primitive);
        var registration = _families.Register(
            family.Primitive,
            family,
            new ProviderMetadata(
                Contract: "loader-family",
                ContractVersion: SupportedContractVersion,
                Description: family.Label),
            owner);
        if (!registration.IsActive)
            return false;
        _handles[family.Primitive] = registration;
        return true;
    }

    /// <summary>Adds every family one provider contributes.</summary>
    public void Register(ILoaderFamilyProvider provider, string? owner = null)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (provider.ContractVersion != SupportedContractVersion)
        {
            var primitive = provider.Families.FirstOrDefault()?.Primitive ?? string.Empty;
            lock (_cacheGate)
            {
                _rejections.Add(new LoaderFamilyRejection(
                    owner ?? "host",
                    primitive,
                    SupportedContractVersion,
                    provider.ContractVersion));
                _rejectionsSnapshot = null;
            }
            return;
        }
        foreach (var family in provider.Families)
            Register(family, owner);
    }

    /// <summary>Removes one family by primitive. False when no family owns it.</summary>
    public bool Remove(string primitive)
    {
        if (string.IsNullOrWhiteSpace(primitive))
            return false;
        if (!_handles.Remove(primitive, out var handle))
            return false;
        handle.Dispose();
        return true;
    }

    /// <summary>Finds one family by primitive, or null.</summary>
    public LoaderFamily? Find(string? primitive) =>
        string.IsNullOrWhiteSpace(primitive) ? null : _families.Find(primitive);

    /// <summary>Finds one family or throws the stable unsupported-primitive error.</summary>
    public LoaderFamily Require(string primitive) =>
        Find(primitive)
        ?? throw new InvalidOperationException(
            $"Loader primitive '{primitive}' is not part of a supported family.");
}

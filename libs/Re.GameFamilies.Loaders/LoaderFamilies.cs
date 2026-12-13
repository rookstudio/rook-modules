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
    public string ProfileContentRoot { get; init; } = "BepInEx";

    /// <summary>The directories linked into the game for a content profile.</summary>
    public IReadOnlyList<string> ProfileContentDirectories { get; init; } =
        ["plugins", "config", "patchers", "monomod"];

    /// <summary>The loader configuration file a new profile copies, relative to the game and
    /// profile root. Empty when the family has no seed file.</summary>
    public string ConfigRelativePath { get; init; } = "BepInEx/config/BepInEx.cfg";
}

/// <summary>One compiled loader-family contribution. A provider module assembles its descriptors
/// without pack data; pack validation and the runtime resolve primitives through the registry.</summary>
public interface ILoaderFamilyProvider
{
    /// <summary>The families this provider contributes.</summary>
    IReadOnlyList<LoaderFamily> Families { get; }
}

/// <summary>A keyed set of loader-family descriptors built from providers. Registration is by
/// primitive, so a duplicate is kept apart and both owner and conflict diagnostics stay visible.</summary>
public sealed class LoaderFamilyRegistry
{
    private readonly ProviderRegistry<string, LoaderFamily> _families =
        new(StringComparer.Ordinal, ProviderConflictPolicy.FirstWins);
    private readonly Dictionary<string, ProviderRegistration<string, LoaderFamily>> _handles =
        new(StringComparer.Ordinal);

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
    public IReadOnlyList<LoaderFamily> All =>
        _families.Entries().Select(entry => entry.Provider).ToArray();

    /// <summary>Every registered entry with its owner and metadata.</summary>
    public IReadOnlyList<ProviderEntry<string, LoaderFamily>> Entries =>
        _families.Entries();

    /// <summary>Duplicate decisions that were kept rather than thrown.</summary>
    public IReadOnlyList<ProviderConflict<string>> Conflicts => _families.Conflicts;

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
            new ProviderMetadata(Description: family.Label),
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

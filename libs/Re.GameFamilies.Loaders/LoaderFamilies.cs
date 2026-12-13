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
}

public static class LoaderFamilies
{
    /// <summary>The pack family every BepInEx variant belongs to.</summary>
    public const string BepInExFamilyName = "bepinex-thunderstore/v1";

    /// <summary>The pack family MelonLoader belongs to.</summary>
    public const string MelonLoaderFamilyName = "melonloader-thunderstore/v1";

    public static readonly LoaderFamily BepInEx5 = new(
        "bepinex5.loader",
        BepInExFamilyName,
        "bepinex.content-profile",
        null,
        "BepInEx",
        "BepInEx/core/BepInEx.Preloader.dll",
        ["BepInEx", "doorstop_libs"],
        ["BepInEx/LogOutput.log"],
        ["BepInEx/config"],
        (zip, packageNamespace, packageName, _, warnings) =>
            BepInExPackageMapper.Map(zip, packageNamespace, packageName, warnings));

    public static readonly LoaderFamily BepInEx6 = new(
        "bepinex6.loader",
        BepInExFamilyName,
        "bepinex.content-profile",
        null,
        "BepInEx",
        "BepInEx/core/BepInEx.Preloader.Core.dll",
        ["BepInEx", "doorstop_libs", "dotnet"],
        ["BepInEx/LogOutput.log"],
        ["BepInEx/config"],
        (zip, packageNamespace, packageName, _, warnings) =>
            BepInExPackageMapper.Map(zip, packageNamespace, packageName, warnings));

    public static readonly LoaderFamily MelonLoader = new(
        "melonloader.loader",
        MelonLoaderFamilyName,
        "melonloader.content-profile",
        "recursive",
        "MelonLoader",
        "MelonLoader/net6/MelonLoader.dll",
        ["MelonLoader"],
        ["MelonLoader/Latest.log"],
        ["UserData"],
        (zip, packageNamespace, packageName, variant, warnings) =>
            MelonLoaderPackageMapper.Map(
                zip, packageNamespace, packageName, variant, warnings));

    public static IReadOnlyList<LoaderFamily> All { get; } =
        [BepInEx5, BepInEx6, MelonLoader];

    public static LoaderFamily? Find(string? primitive) =>
        string.IsNullOrWhiteSpace(primitive)
            ? null
            : All.FirstOrDefault(family =>
                string.Equals(family.Primitive, primitive, StringComparison.Ordinal));

    public static LoaderFamily Require(string primitive) =>
        Find(primitive)
        ?? throw new InvalidOperationException(
            $"Loader primitive '{primitive}' is not part of a supported family.");
}

/// <summary>A keyed set of loader-family descriptors. The built-ins seed the registry; a
/// first-party or third-party family can add its compiled descriptor without changing pack data.
/// Registration is by primitive, so a duplicate is refused before it can shadow another family.</summary>
public sealed class LoaderFamilyRegistry
{
    private readonly Dictionary<string, LoaderFamily> _families = new(StringComparer.Ordinal);
    private readonly List<string> _order = [];

    /// <summary>Creates a registry seeded with the built-in BepInEx 5, BepInEx 6 and
    /// MelonLoader descriptors. Pass an explicit sequence to start with a different seed.</summary>
    public LoaderFamilyRegistry(IEnumerable<LoaderFamily>? seed = null)
    {
        foreach (var family in seed ?? LoaderFamilies.All)
            Register(family);
    }

    /// <summary>Every registered family in registration order.</summary>
    public IReadOnlyList<LoaderFamily> All => [.. _order.Select(primitive => _families[primitive])];

    /// <summary>Adds a family. False when its primitive is already registered.</summary>
    public bool Register(LoaderFamily family)
    {
        ArgumentNullException.ThrowIfNull(family);
        ArgumentException.ThrowIfNullOrWhiteSpace(family.Primitive);
        if (!_families.TryAdd(family.Primitive, family))
            return false;
        _order.Add(family.Primitive);
        return true;
    }

    /// <summary>Removes one family by primitive. False when no family owns it.</summary>
    public bool Remove(string primitive)
    {
        if (string.IsNullOrWhiteSpace(primitive) || !_families.Remove(primitive))
            return false;
        _order.Remove(primitive);
        return true;
    }

    /// <summary>Finds one family by primitive, or null.</summary>
    public LoaderFamily? Find(string? primitive) =>
        string.IsNullOrWhiteSpace(primitive) ? null : _families.GetValueOrDefault(primitive);

    /// <summary>Finds one family or throws the stable unsupported-primitive error.</summary>
    public LoaderFamily Require(string primitive) =>
        Find(primitive)
        ?? throw new InvalidOperationException(
            $"Loader primitive '{primitive}' is not part of a supported family.");
}

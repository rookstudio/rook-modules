namespace Re.GameFamilies.Loaders;

/// <summary>The one closed descriptor of a loader family: the primitive, its preloader and owned
/// roots, the profile primitive/variant, the display label and the package mapper. Pack
/// validation, the runtime, the generator and the gateway all read these facts from here instead
/// of repeating switches.</summary>
internal sealed record LoaderFamily(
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

internal static class LoaderFamilies
{
    /// <summary>The pack family every BepInEx variant belongs to.</summary>
    internal const string BepInExFamilyName = "bepinex-thunderstore/v1";

    /// <summary>The pack family MelonLoader belongs to.</summary>
    internal const string MelonLoaderFamilyName = "melonloader-thunderstore/v1";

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

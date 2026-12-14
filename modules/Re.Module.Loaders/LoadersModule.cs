using Re.GameFamilies.Loaders;
using Re.Module.Sdk;
using Re.Product;

[assembly: LauncherModuleContract(ModuleContract.Version)]

namespace Re.Module.Loaders;

/// <summary>The first-party loader families as compiled providers. A family is pack data about a
/// loader, never a switch inside a consumer: recipes resolves primitives through the registry this
/// module publishes.</summary>
public sealed class BepInEx5LoaderProvider : ILoaderFamilyProvider
{
    /// <summary>The BepInEx 5 descriptor.</summary>
    public LoaderFamily Family { get; } = new(
        "bepinex5.loader",
        "bepinex-thunderstore/v1",
        "bepinex.content-profile",
        null,
        "BepInEx",
        "BepInEx/core/BepInEx.Preloader.dll",
        ["BepInEx", "doorstop_libs"],
        ["BepInEx/LogOutput.log"],
        ["BepInEx/config"],
        (zip, packageNamespace, packageName, _, warnings) =>
            BepInExPackageMapper.Map(zip, packageNamespace, packageName, warnings))
    {
        LogLevelPattern = @"^\s*\[(?<level>Fatal|Error|Warn|Warning|Info|Debug|Message)\s*:",
        InstallRules =
        [
            new LoaderInstallRule(
                "bepinex.package",
                "bepinex.plugin",
                100,
                (zip, request, warnings) => new LoaderInstallPlan(
                    "bepinex.package",
                    "bepinex.plugin",
                    BepInExPackageMapper.Map(
                        zip, request.Namespace, request.Name, warnings),
                    [],
                    [])),
        ],
        ProfileContentRoot = "BepInEx",
        ProfileContentDirectories = ["plugins", "config", "patchers", "monomod"],
        ConfigRelativePath = "BepInEx/config/BepInEx.cfg",
    };

    /// <inheritdoc />
    public IReadOnlyList<LoaderFamily> Families => [Family];
}

/// <summary>The BepInEx 6 descriptor.</summary>
public sealed class BepInEx6LoaderProvider : ILoaderFamilyProvider
{
    /// <summary>The BepInEx 6 descriptor.</summary>
    public LoaderFamily Family { get; } = new(
        "bepinex6.loader",
        "bepinex-thunderstore/v1",
        "bepinex.content-profile",
        null,
        "BepInEx",
        "BepInEx/core/BepInEx.Preloader.Core.dll",
        ["BepInEx", "doorstop_libs", "dotnet"],
        ["BepInEx/LogOutput.log"],
        ["BepInEx/config"],
        (zip, packageNamespace, packageName, _, warnings) =>
            BepInExPackageMapper.Map(zip, packageNamespace, packageName, warnings))
    {
        LogLevelPattern = @"^\s*\[(?<level>Fatal|Error|Warn|Warning|Info|Debug|Message)\s*:",
        InstallRules =
        [
            new LoaderInstallRule(
                "bepinex.package",
                "bepinex.plugin",
                100,
                (zip, request, warnings) => new LoaderInstallPlan(
                    "bepinex.package",
                    "bepinex.plugin",
                    BepInExPackageMapper.Map(
                        zip, request.Namespace, request.Name, warnings),
                    [],
                    [])),
        ],
        ProfileContentRoot = "BepInEx",
        ProfileContentDirectories = ["plugins", "config", "patchers", "monomod"],
        ConfigRelativePath = "BepInEx/config/BepInEx.cfg",
    };

    /// <inheritdoc />
    public IReadOnlyList<LoaderFamily> Families => [Family];
}

/// <summary>The recursive MelonLoader descriptor.</summary>
public sealed class MelonLoaderProvider : ILoaderFamilyProvider
{
    /// <summary>The recursive MelonLoader descriptor.</summary>
    public LoaderFamily Family { get; } = new(
        "melonloader.loader",
        "melonloader-thunderstore/v1",
        "melonloader.content-profile",
        "recursive",
        "MelonLoader",
        "MelonLoader/net6/MelonLoader.dll",
        ["MelonLoader"],
        ["MelonLoader/Latest.log"],
        ["UserData"],
        (zip, packageNamespace, packageName, variant, warnings) =>
            MelonLoaderPackageMapper.Map(
                zip, packageNamespace, packageName, variant, warnings))
    {
        InstallRules =
        [
            new LoaderInstallRule(
                "melonloader.recursive",
                "melonloader.mod",
                100,
                (zip, request, warnings) => new LoaderInstallPlan(
                    "melonloader.recursive",
                    "melonloader.mod",
                    MelonLoaderPackageMapper.Map(
                        zip,
                        request.Namespace,
                        request.Name,
                        request.Variant,
                        warnings),
                    [],
                    [])),
        ],
        ProfileContentRoot = string.Empty,
        ProfileContentDirectories = ["Mods", "UserData"],
        ConfigRelativePath = string.Empty,
    };

    /// <inheritdoc />
    public IReadOnlyList<LoaderFamily> Families => [Family];
}

/// <summary>The one place that names the first-party providers, for a module, a generator or a
/// test that deliberately chooses them.</summary>
public static class FirstPartyLoaderFamilies
{
    /// <summary>Every first-party provider in stable order.</summary>
    public static IReadOnlyList<ILoaderFamilyProvider> Providers { get; } =
    [
        new BepInEx5LoaderProvider(),
        new BepInEx6LoaderProvider(),
        new MelonLoaderProvider(),
    ];

    /// <summary>Builds a registry from every first-party provider.</summary>
    public static LoaderFamilyRegistry CreateRegistry(string owner = "loaders") =>
        LoaderFamilyRegistry.FromProviders(owner, [.. Providers]);
}

/// <summary>Publishes the first-party loader-family registry for consumers such as recipes.</summary>
public sealed class LoadersModule : ILauncherModule
{
    /// <inheritdoc />
    public string Id => "loaders";

    /// <inheritdoc />
    public IReadOnlyList<ModuleCommandGroup> Groups => [];

    /// <inheritdoc />
    public void Register(IModuleBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.Provide(FirstPartyLoaderFamilies.CreateRegistry(Id));
    }
}

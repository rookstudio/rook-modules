using Re.GameFamilies.Loaders;
using Re.GameKit;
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

/// <summary>The classic MelonLoader descriptor. Classic archives install an explicit
/// <c>Mods/</c> or <c>UserData/</c> tree instead of the recursive per-package directory, so the
/// family rejects every other profile variant.</summary>
public sealed class ClassicMelonLoaderProvider : ILoaderFamilyProvider
{
    /// <summary>The pack-selectable loader primitive.</summary>
    public const string PrimitiveId = "melonloader.classic";

    /// <summary>The family id shared by packs for this loader.</summary>
    public const string FamilyId = "melonloader-classic/v1";

    /// <summary>The pack-selectable profile primitive.</summary>
    public const string ProfilePrimitiveId = "melonloader.classic-profile";

    /// <summary>The only profile variant this family installs.</summary>
    public const string Variant = "classic";

    /// <summary>The preloader file relative to the game directory.</summary>
    public const string PreloaderRelativePath = "MelonLoader/Dependencies/Bootstrap.dll";

    /// <summary>The classic MelonLoader descriptor.</summary>
    public LoaderFamily Family { get; } = new(
        PrimitiveId,
        FamilyId,
        ProfilePrimitiveId,
        Variant,
        "MelonLoader (classic)",
        PreloaderRelativePath,
        ["MelonLoader", "Mods", "UserData"],
        ["MelonLoader/Latest.log"],
        ["UserData"],
        (zip, _, _, variant, warnings) => ExtendedLoaderMappings.MapClassic(zip, variant, warnings))
    {
        InstallRules =
        [
            new LoaderInstallRule(
                "melonloader.classic-archive",
                "melonloader.mod",
                100,
                ExtendedLoaderMappings.PlanClassic),
        ],
        ProfileContentRoot = string.Empty,
        ProfileContentDirectories = ["Mods", "UserData"],
        ConfigRelativePath = "UserData/MelonPreferences.cfg",
    };

    /// <inheritdoc />
    public IReadOnlyList<LoaderFamily> Families => [Family];
}

/// <summary>The UnityModManager descriptor. The loader lives in <c>UnityModManager/</c> and mods
/// are installed under the game-root <c>Mods/</c> directory.</summary>
public sealed class UnityModManagerProvider : ILoaderFamilyProvider
{
    /// <summary>The pack-selectable loader primitive.</summary>
    public const string PrimitiveId = "umm.loader";

    /// <summary>The family id shared by packs for this loader.</summary>
    public const string FamilyId = "umm/v1";

    /// <summary>The pack-selectable profile primitive.</summary>
    public const string ProfilePrimitiveId = "umm.content-profile";

    /// <summary>The preloader file relative to the game directory.</summary>
    public const string PreloaderRelativePath = "UMM/Core/UnityModManager.dll";

    /// <summary>The UnityModManager descriptor.</summary>
    public LoaderFamily Family { get; } = new(
        PrimitiveId,
        FamilyId,
        ProfilePrimitiveId,
        null,
        "Unity Mod Manager",
        PreloaderRelativePath,
        ["UMM", "doorstop_libs", "Mods"],
        ["Log.txt"],
        [],
        (zip, packageNamespace, packageName, _, warnings) =>
            ExtendedLoaderMappings.MapUnityModManager(
                zip, packageNamespace, packageName, warnings))
    {
        InstallRules =
        [
            new LoaderInstallRule(
                "umm.archive",
                "umm.mod",
                100,
                ExtendedLoaderMappings.PlanUnityModManager),
        ],
        ProfileContentRoot = string.Empty,
        ProfileContentDirectories = ["Mods"],
    };

    /// <inheritdoc />
    public IReadOnlyList<LoaderFamily> Families => [Family];
}

/// <summary>The Northstar descriptor. Northstar keeps its launcher and runtime DLL beside the
/// game executable while mods and native plugins live in <c>mods/</c> and <c>plugins/</c>.</summary>
public sealed class NorthstarProvider : ILoaderFamilyProvider
{
    /// <summary>The pack-selectable loader primitive.</summary>
    public const string PrimitiveId = "northstar.loader";

    /// <summary>The family id shared by packs for this loader.</summary>
    public const string FamilyId = "northstar/v1";

    /// <summary>The pack-selectable profile primitive.</summary>
    public const string ProfilePrimitiveId = "northstar.content-profile";

    /// <summary>The runtime assembly the launcher loads, relative to the game directory.</summary>
    public const string PreloaderRelativePath = "Northstar/R2Northstar/Northstar.dll";

    /// <summary>The Northstar descriptor.</summary>
    public LoaderFamily Family { get; } = new(
        PrimitiveId,
        FamilyId,
        ProfilePrimitiveId,
        null,
        "Northstar",
        PreloaderRelativePath,
        ["Northstar"],
        [],
        [],
        (zip, _, _, _, warnings) =>
            ExtendedLoaderMappings.MapNorthstar(zip, warnings) ?? [])
    {
        InstallRules =
        [
            new LoaderInstallRule(
                "northstar.archive",
                "northstar.mod",
                100,
                ExtendedLoaderMappings.PlanNorthstar),
        ],
        ProfileContentRoot = "Northstar/R2Northstar",
        ProfileContentDirectories = ["mods", "plugins"],
        MergeProfileContent = true,
    };

    /// <inheritdoc />
    public IReadOnlyList<LoaderFamily> Families => [Family];
}

/// <summary>The GDWeave descriptor. The loader owns <c>GDWeave/</c> and its mods are installed
/// under <c>GDWeave/mods/</c>.</summary>
public sealed class GDWeaveProvider : ILoaderFamilyProvider
{
    /// <summary>The pack-selectable loader primitive.</summary>
    public const string PrimitiveId = "gdweave.loader";

    /// <summary>The family id shared by packs for this loader.</summary>
    public const string FamilyId = "gdweave/v1";

    /// <summary>The pack-selectable profile primitive.</summary>
    public const string ProfilePrimitiveId = "gdweave.content-profile";

    /// <summary>The loader assembly, relative to the game directory.</summary>
    public const string PreloaderRelativePath = "GDWeave/core/GDWeave.dll";

    /// <summary>The GDWeave descriptor.</summary>
    public LoaderFamily Family { get; } = new(
        PrimitiveId,
        FamilyId,
        ProfilePrimitiveId,
        null,
        "GDWeave",
        PreloaderRelativePath,
        ["GDWeave"],
        [],
        [],
        (zip, _, _, _, warnings) =>
            ExtendedLoaderMappings.MapFixedRoots(
                zip, ["mods"], "GDWeave", null, warnings) ?? [])
    {
        InstallRules =
        [
            new LoaderInstallRule(
                "gdweave.archive",
                "gdweave.mod",
                100,
                (zip, _, warnings) => ExtendedLoaderMappings.PlanFixedRoots(
                    zip,
                    ["mods"],
                    "GDWeave",
                    null,
                    "gdweave.archive",
                    "gdweave.mod",
                    warnings)),
        ],
        ProfileContentRoot = "GDWeave",
        ProfileContentDirectories = ["mods"],
    };

    /// <inheritdoc />
    public IReadOnlyList<LoaderFamily> Families => [Family];
}

/// <summary>The Shimloader descriptor. The loader owns <c>Shimloader/</c> and its mods are
/// installed under <c>Shimloader/mods/</c>; no game pin or pack is shipped here.</summary>
public sealed class ShimloaderProvider : ILoaderFamilyProvider
{
    /// <summary>The pack-selectable loader primitive.</summary>
    public const string PrimitiveId = "shimloader.loader";

    /// <summary>The family id shared by packs for this loader.</summary>
    public const string FamilyId = "shimloader/v1";

    /// <summary>The pack-selectable profile primitive.</summary>
    public const string ProfilePrimitiveId = "shimloader.content-profile";

    /// <summary>The loader assembly, relative to the game directory.</summary>
    public const string PreloaderRelativePath = "UE4SS/UE4SS.dll";

    /// <summary>The Shimloader descriptor.</summary>
    public LoaderFamily Family { get; } = new(
        PrimitiveId,
        FamilyId,
        ProfilePrimitiveId,
        null,
        "Shimloader",
        PreloaderRelativePath,
        ["UE4SS"],
        [],
        [],
        (zip, _, _, _, warnings) =>
            ExtendedLoaderMappings.MapFixedRoots(
                zip, ["Mods"], string.Empty, null, warnings) ?? [])
    {
        InstallRules =
        [
            new LoaderInstallRule(
                "shimloader.archive",
                "shimloader.mod",
                100,
                (zip, _, warnings) => ExtendedLoaderMappings.PlanFixedRoots(
                    zip,
                    ["Mods"],
                    string.Empty,
                    null,
                    "shimloader.archive",
                    "shimloader.mod",
                    warnings)),
        ],
        ProfileContentRoot = string.Empty,
        ProfileContentDirectories = ["Mods"],
    };

    /// <inheritdoc />
    public IReadOnlyList<LoaderFamily> Families => [Family];
}

/// <summary>The archive mapping shared by the descriptor-only loader families. It preserves the
/// declared loader tree, canonicalizes the root spelling, rejects unsafe or case-colliding
/// destinations, and optionally installs root-level mod DLLs into one package directory.</summary>
internal static class ExtendedLoaderMappings
{
    internal static IReadOnlyList<PackageFile> MapClassic(
        byte[] zip,
        string variant,
        ICollection<string> warnings)
    {
        RequireVariant(variant, ClassicMelonLoaderProvider.Variant, "MelonLoader");
        return MapFixedRoots(
            zip,
            ["Mods", "UserData"],
            string.Empty,
            null,
            warnings) ?? [];
    }

    internal static LoaderInstallPlan? PlanClassic(
        byte[] zip,
        LoaderInstallRequest request,
        ICollection<string> warnings)
    {
        RequireVariant(
            request.Variant,
            ClassicMelonLoaderProvider.Variant,
            "MelonLoader");
        var files = MapFixedRoots(
            zip,
            ["Mods", "UserData"],
            string.Empty,
            null,
            warnings);
        return files is null
            ? null
            : new LoaderInstallPlan(
                "melonloader.classic-archive",
                "melonloader.mod",
                files,
                [],
                []);
    }

    internal static IReadOnlyList<PackageFile> MapUnityModManager(
        byte[] zip,
        string packageNamespace,
        string packageName,
        ICollection<string> warnings) =>
        UmmFiles(
            MapFixedRoots(
                zip,
                ["Mods"],
                string.Empty,
                PackageDirectory(packageNamespace, packageName),
                warnings) ?? []);

    internal static LoaderInstallPlan? PlanUnityModManager(
        byte[] zip,
        LoaderInstallRequest request,
        ICollection<string> warnings)
    {
        var files = MapFixedRoots(
            zip,
            ["Mods"],
            string.Empty,
            PackageDirectory(request.Namespace, request.Name),
            warnings);
        return files is null
            ? null
            : new LoaderInstallPlan("umm.archive", "umm.mod", UmmFiles(files), [], []);
    }

    internal static IReadOnlyList<PackageFile>? MapNorthstar(
        byte[] zip,
        ICollection<string> warnings) =>
        MapReplacedRoots(
            zip,
            [
                ("mods", "Northstar/R2Northstar/mods"),
                ("plugins", "Northstar/R2Northstar/plugins"),
            ],
            warnings);

    internal static LoaderInstallPlan? PlanNorthstar(
        byte[] zip,
        LoaderInstallRequest request,
        ICollection<string> warnings)
    {
        _ = request;
        var files = MapNorthstar(zip, warnings);
        return files is null
            ? null
            : new LoaderInstallPlan("northstar.archive", "northstar.mod", files, [], []);
    }

    private static IReadOnlyList<PackageFile> UmmFiles(IReadOnlyList<PackageFile> files) =>
        files
            .Select(file => file.Path.StartsWith("Mods/", StringComparison.Ordinal)
                || file.Path.Equals("Mods", StringComparison.Ordinal)
                    ? file
                    : new PackageFile("Mods/" + file.Path, file.Content))
            .ToArray();

    private static IReadOnlyList<PackageFile>? MapReplacedRoots(
        byte[] zip,
        IReadOnlyList<(string Source, string Target)> mappings,
        ICollection<string> warnings)
    {
        ArgumentNullException.ThrowIfNull(zip);
        ArgumentNullException.ThrowIfNull(mappings);
        ArgumentNullException.ThrowIfNull(warnings);
        var entries = ArchiveReader.Read(zip);
        ArchiveReader.RequireFiles(entries);
        var selected = new List<(ArchiveEntryData Entry, string Path)>();
        foreach (var entry in entries)
        {
            if (entry.IsDirectory || ArchiveReader.IsRootDocumentation(entry.Path))
                continue;
            foreach (var (source, target) in mappings)
            {
                if (entry.Path.Length > source.Length
                    && entry.Path.StartsWith(source + "/", StringComparison.OrdinalIgnoreCase))
                {
                    selected.Add((
                        entry,
                        target + "/" + entry.Path[(source.Length + 1)..]));
                    break;
                }
            }
        }
        if (selected.Count == 0)
        {
            warnings.Add("The archive has no files for this loader's declared roots.");
            return null;
        }
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var folded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (entry, path) in selected)
        {
            if (!PathSafety.TryRelative(path, out var normalized)
                || !string.Equals(normalized, path, StringComparison.Ordinal)
                || path.Contains('\\', StringComparison.Ordinal))
            {
                throw new InvalidDataException(
                    $"'{entry.Path}' maps to a path outside the profile.");
            }
            if (!folded.Add(path))
            {
                throw new InvalidDataException(
                    $"'{entry.Path}' maps to '{path}', which differs only by case from another "
                    + "entry; the profile is not portable to Windows.");
            }
            if (!files.TryAdd(path, entry.Content))
            {
                throw new InvalidDataException(
                    $"'{entry.Path}' maps to '{path}', which another entry already owns.");
            }
        }
        return files
            .Select(pair => new PackageFile(pair.Key, pair.Value))
            .OrderBy(file => file.Path, StringComparer.Ordinal)
            .ToArray();
    }

    internal static LoaderInstallPlan? PlanFixedRoots(
        byte[] zip,
        IReadOnlyList<string> roots,
        string destinationRoot,
        string? rootDllDirectory,
        string ruleId,
        string modType,
        ICollection<string> warnings)
    {
        var files = MapFixedRoots(
            zip,
            roots,
            destinationRoot,
            rootDllDirectory,
            warnings);
        return files is null
            ? null
            : new LoaderInstallPlan(ruleId, modType, files, [], []);
    }

    internal static IReadOnlyList<PackageFile>? MapFixedRoots(
        byte[] zip,
        IReadOnlyList<string> roots,
        string destinationRoot,
        string? rootDllDirectory,
        ICollection<string> warnings)
    {
        ArgumentNullException.ThrowIfNull(zip);
        ArgumentNullException.ThrowIfNull(roots);
        ArgumentNullException.ThrowIfNull(warnings);
        if (roots.Count == 0)
            throw new ArgumentException("at least one loader root is required", nameof(roots));
        if (rootDllDirectory is not null
            && !PathSafety.TryFileStem(rootDllDirectory, 128, out var directoryReason))
        {
            throw new ArgumentException(directoryReason, nameof(rootDllDirectory));
        }
        if (destinationRoot.Length > 0
            && (!PathSafety.TryRelative(destinationRoot, out var rootReason)
                || !string.Equals(rootReason, destinationRoot, StringComparison.Ordinal)))
        {
            throw new ArgumentException(
                $"destination root '{destinationRoot}' is not confined", nameof(destinationRoot));
        }

        var entries = ArchiveReader.Read(zip);
        ArchiveReader.RequireFiles(entries);
        var selected = entries
            .Where(entry => !entry.IsDirectory
                && !ArchiveReader.IsRootDocumentation(entry.Path))
            .Select(entry => (
                Entry: entry,
                Path: Destination(entry.Path, roots, destinationRoot, rootDllDirectory)))
            .Where(candidate => candidate.Path is not null)
            .ToArray();
        if (selected.Length == 0)
        {
            warnings.Add("The archive has no files for this loader's declared roots.");
            return null;
        }

        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var folded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in selected)
        {
            var path = candidate.Path!;
            if (!PathSafety.TryRelative(path, out var normalized)
                || !string.Equals(normalized, path, StringComparison.Ordinal)
                || path.Contains('\\', StringComparison.Ordinal))
            {
                throw new InvalidDataException(
                    $"'{candidate.Entry.Path}' maps to a path outside the profile.");
            }
            if (!folded.Add(path))
            {
                throw new InvalidDataException(
                    $"'{candidate.Entry.Path}' maps to '{path}', which differs only by case from "
                    + "another entry; the profile is not portable to Windows.");
            }
            if (!files.TryAdd(path, candidate.Entry.Content))
            {
                throw new InvalidDataException(
                    $"'{candidate.Entry.Path}' maps to '{path}', which another entry already owns.");
            }
        }
        return files
            .Select(pair => new PackageFile(pair.Key, pair.Value))
            .OrderBy(file => file.Path, StringComparer.Ordinal)
            .ToArray();
    }

    private static string? Destination(
        string path,
        IReadOnlyList<string> roots,
        string destinationRoot,
        string? rootDllDirectory)
    {
        foreach (var root in roots)
        {
            if (path.Length > root.Length
                && path.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase))
            {
                var canonical = root + path[root.Length..];
                return destinationRoot.Length == 0
                    ? canonical
                    : $"{destinationRoot}/{canonical}";
            }
        }
        if (rootDllDirectory is not null
            && !path.Contains('/', StringComparison.Ordinal)
            && path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            var canonical = $"{rootDllDirectory}/{path}";
            return destinationRoot.Length == 0
                ? canonical
                : $"{destinationRoot}/{canonical}";
        }
        return null;
    }

    private static string PackageDirectory(string packageNamespace, string packageName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packageNamespace);
        ArgumentException.ThrowIfNullOrWhiteSpace(packageName);
        var directory = $"{packageNamespace.Trim()}-{packageName.Trim()}";
        if (!PathSafety.TryFileStem(directory, 128, out var reason))
            throw new ArgumentException(reason, nameof(packageName));
        return directory;
    }

    private static void RequireVariant(string variant, string expected, string loader)
    {
        if (!string.Equals(variant, expected, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"{loader} profile variant '{variant}' needs install rules this family does "
                + $"not express; use '{expected}'.");
        }
    }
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
        new ClassicMelonLoaderProvider(),
        new UnityModManagerProvider(),
        new NorthstarProvider(),
        new GDWeaveProvider(),
        new ShimloaderProvider(),
    ];

    /// <summary>Builds a registry from every first-party provider.</summary>
    public static LoaderFamilyRegistry CreateRegistry(string owner = "loaders") =>
        LoaderFamilyRegistry.FromProviders(owner, [.. Providers]);
}

/// <summary>Adds provider descriptors to the registry already in the composition. A second
/// provider module merges into that exact registry instead of replacing it, so primitives
/// contributed by an earlier module stay resolvable.</summary>
public static class LoaderFamilyComposition
{
    /// <summary>Registers every provider into the existing registry, or publishes a new one when
    /// the composition has none yet. Returns the registry consumers should resolve through.</summary>
    public static LoaderFamilyRegistry Register(
        ModuleServices services,
        string owner,
        params ILoaderFamilyProvider[] providers)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentNullException.ThrowIfNull(providers);
        var registry = services.Find<LoaderFamilyRegistry>();
        if (registry is null)
        {
            registry = new LoaderFamilyRegistry(providers, owner);
            services.Provide(registry);
            return registry;
        }
        foreach (var provider in providers)
            registry.Register(provider, owner);
        return registry;
    }

    /// <summary>Registers every provider through a module builder's service bag.</summary>
    public static LoaderFamilyRegistry Register(
        IModuleConfiguration builder,
        string owner,
        params ILoaderFamilyProvider[] providers)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return Register(builder.Services, owner, providers);
    }
}

/// <summary>Publishes the first-party loader-family registry for consumers such as recipes.</summary>
public sealed class LoadersModule : ILauncherModule
{
    /// <inheritdoc />
    public string Id => "loaders";

    /// <inheritdoc />
    public IReadOnlyList<ModuleCommandGroup> Groups => [];

    /// <inheritdoc />
    public void Configure(IModuleConfiguration builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        LoaderFamilyComposition.Register(builder, Id, [.. FirstPartyLoaderFamilies.Providers]);
    }
}

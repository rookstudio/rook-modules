using System.Globalization;
using Re.GameFamilies.Content;
using Re.GameFamilies.Loaders;
using Re.GameKit;
using Re.Module.Sdk;
using Re.Platform;
using Re.Platform.Local;
using Re.Product;
using Re.Vocab.Core;

namespace Re.Module.Recipes;

/// <summary>One pack's local state, read through its store integration, the loader manifest and
/// the active profile. It never fetches metadata, never creates a profile and never launches a
/// game.</summary>
internal sealed record RecipePackStatus(
    GamePack Pack,
    bool StoreFound,
    string? StoreRoot,
    StoreApp? App,
    LoaderState Loader,
    ProfileSummary? ActiveProfile,
    int EnabledMods,
    int ProfileCount,
    bool Running,
    string LayoutRoot,
    string? GameDirectory,
    string Next)
{
    public bool Installed => App is { Installed: true }
        && !string.IsNullOrWhiteSpace(GameDirectory)
        && Directory.Exists(GameDirectory);
}

/// <summary>One resolved direct launch: the program, its arguments, the working directory and the
/// store-provided identity variables. It is pure data so a plan can be asserted without starting
/// a process.</summary>
internal sealed record RecipeContext(
    RecipePackStatus Status,
    LoaderLayout Layout,
    LoaderInstaller Loader,
    IContentProfiles Profiles);

/// <summary>One resolved direct launch: the program, its arguments, the working directory and the
/// store-provided identity variables. It is pure data so a plan can be asserted without starting a
/// process.</summary>
internal sealed record RecipeLaunchPlan(
    string Mode,
    string Program,
    IReadOnlyList<string> Arguments,
    string WorkingDirectory,
    IReadOnlyDictionary<string, string> Environment)
{
    public string Command =>
        string.Join(' ', new[] { Program }.Concat(Arguments).Select(Quote));

    private static string Quote(string value) =>
        value.Contains(' ', StringComparison.Ordinal) ? $"\"{value}\"" : value;
}

/// <summary>The shared composition for every pack: store discovery, loader/profile primitives and
/// the neutral status records. It names no game or store; every game and store fact comes from a
/// pack and the registered store integration.</summary>
internal sealed partial class RecipeRuntime
{
    private static readonly TimeSpan StoreDiscoveryLifetime = TimeSpan.FromSeconds(3);

    private static readonly string[] SafeEnvironmentNames =
    [
        "APPDATA", "COMSPEC", "DBUS_SESSION_BUS_ADDRESS", "DISPLAY", "HOME", "LANG",
        "LC_ALL", "LC_CTYPE", "LOCALAPPDATA", "LOGNAME", "PATH", "PATHEXT", "PULSE_SERVER",
        "SystemRoot", "TEMP", "TMP", "TMPDIR", "TZ", "USER", "USERPROFILE",
        "WAYLAND_DISPLAY", "WINDIR", "XAUTHORITY", "XDG_CONFIG_HOME", "XDG_DATA_HOME",
        "XDG_RUNTIME_DIR",
    ];

    private readonly ProductPaths _paths;
    private readonly HttpClient _http;
    private readonly IProcessQuery? _processes;
    private readonly IPackAdmission? _admission;
    private readonly IGameStatusRegistry? _games;
    private readonly Func<GamePack, IPackageSource>? _sourceFactory;
    private readonly Lazy<PackageGameCatalog> _gameCatalog;
    private readonly StoreIntegrationRegistry _stores;
    private readonly IReadOnlyDictionary<string, string[]> _storeIdsByKind;
    private readonly object _storeGate = new();
    private readonly Dictionary<string, StoreDiscovery> _storeDiscovery = new(StringComparer.Ordinal);

    private sealed record StoreDiscovery(
        IReadOnlyDictionary<string, StoreApp> Apps,
        DateTimeOffset At);

    public RecipeRuntime(
        ProductPaths paths,
        ModuleOptions options,
        PackCatalog catalog,
        PackVocabulary vocabulary,
        HttpClient http,
        IProcessQuery? processes,
        bool allowEffects,
        IPackAdmission? admission = null,
        IGameStatusRegistry? games = null,
        Func<GamePack, IPackageSource>? sourceFactory = null,
        PackageGameCatalog? gameCatalog = null,
        StoreIntegrationRegistry? stores = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        Catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        Vocabulary = vocabulary ?? throw new ArgumentNullException(nameof(vocabulary));
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _processes = processes;
        AllowEffects = allowEffects;
        _admission = admission;
        _games = games;
        _sourceFactory = sourceFactory;
        _stores = stores ?? new StoreIntegrationRegistry();
        // A provider catalog is only needed by `rl recipe catalog`. Combining it at registration
        // would parse every source's embedded document for commands that never read it.
        _gameCatalog = new Lazy<PackageGameCatalog>(
            () => gameCatalog ?? PackageGameCatalog.Combine(vocabulary.Sources.Catalogs),
            LazyThreadSafetyMode.ExecutionAndPublication);
        _storeIdsByKind = catalog.Registrations
            .Where(pack => !string.IsNullOrWhiteSpace(pack.StoreKind)
                && !string.IsNullOrWhiteSpace(pack.StoreId))
            .GroupBy(pack => pack.StoreKind!, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => group
                    .Select(pack => pack.StoreId!)
                    .Distinct(StringComparer.Ordinal)
                    .ToArray(),
                StringComparer.Ordinal);
    }

    public PackCatalog Catalog { get; }

    /// <summary>The legacy pack-cache directory whose per-module files embedded catalog loads
    /// discard; signed embedded resources are the only catalog source.</summary>
    internal string LegacyPackCacheDirectory => PackCatalog.LegacyCacheDirectory(_paths);

    /// <summary>The registries every pack is resolved against.</summary>
    internal PackVocabulary Vocabulary { get; }

    /// <summary>The host's pack admission port; null when this composition cannot verify a
    /// separately shipped feed.</summary>
    internal IPackAdmission? Admission => _admission;

    /// <summary>Every game the registered source catalogs know, with its pack support. Combined
    /// lazily because only the catalog surface reads it.</summary>
    public PackageGameCatalog GameCatalog => _gameCatalog.Value;

    public bool AllowEffects { get; }

    public IReadOnlyList<GamePack> Packs => Catalog.Packs;

    public IReadOnlyList<PackRegistration> Registrations => Catalog.Registrations;

    /// <summary>Materializes one pack body by id; startup and catalogue-only status paths do not
    /// pay for the other packs.</summary>
    public GamePack RequirePack(string id) =>
        Catalog.Find(id) ?? throw new InvalidOperationException($"Pack '{id}' is not in the catalog.");

    /// <summary>Returns why this pack may not mutate local state, or null when effects are
    /// allowed. Both the embedded index trust and the pack's own effectful-family declaration
    /// are checked so a read-only or mismatched build cannot silently install or delete files.</summary>
    public string? EffectfulRefusal(GamePack pack)
    {
        ArgumentNullException.ThrowIfNull(pack);
        if (_games?.StaticIds.Contains(pack.EcosystemId, StringComparer.Ordinal) == true)
        {
            return $"Game id '{pack.EcosystemId}' is owned by a compiled module, so pack "
                + $"'{pack.Id}' cannot act on it. Remove the pack or the compiled module.";
        }
        if (!pack.Trusted)
        {
            return $"Pack '{pack.Id}' is not admitted by a signed pack index, so it cannot write "
                + "or launch. Repair or reinstall the recipes module.";
        }
        if (pack.External
            && _admission?.RevocationReason(
                pack.Id, pack.Version, pack.AdmissionDigest ?? string.Empty) is { } revocation)
        {
            return $"Pack '{pack.Id}' {revocation}.";
        }
        if (!AllowEffects)
        {
            return "Effectful recipes are disabled for this composition. Repair the signed pack "
                + "index or unset RL_RECIPE_EFFECTS=0.";
        }
        if (StoreOf(pack) is { } declaredStore && _stores.Find(declaredStore.Kind) is null)
        {
            return $"Pack '{pack.Id}' names store kind '{declaredStore.Kind}', but no store "
                + "integration provider is registered for it.";
        }
        if (Vocabulary.Source(pack) is null)
        {
            return $"Pack '{pack.Id}' names package source '{pack.Source.Kind}', but no package "
                + "source provider is registered for it.";
        }
        if (Vocabulary.Families.Find(pack.Loader.Primitive) is null)
        {
            return $"Pack '{pack.Id}' names loader primitive '{pack.Loader.Primitive}', but no "
                + "loader-family provider is registered for it.";
        }
        if (!Vocabulary.IsEffectfulSupported(pack))
        {
            return $"Pack '{pack.Id}' is read-only in this runtime: its launch mode is "
                + $"'{pack.Launch.Default}' and the effectful family gate is not satisfied.";
        }
        return null;
    }

    public GamePack? Find(string? id) =>
        string.IsNullOrWhiteSpace(id) ? null : Catalog.Find(id.Trim());

    /// <summary>The pack's declared store binding, or null when the pack declares none.</summary>
    internal static PackStore? StoreOf(GamePack pack) =>
        pack.Game.Stores is { Count: > 0 } stores ? stores[0] : null;

    /// <summary>The pack's declared store app id, or null when the pack declares no store.</summary>
    internal static string? StoreIdOf(GamePack pack) => StoreOf(pack)?.AppId.Value;

    /// <summary>True when the pack's default launch mode hands the game to its store client. Both
    /// the generic <c>store-handoff</c> mode and the legacy store-kind-prefixed mode are accepted.</summary>
    internal static bool IsStoreHandoff(GamePack pack)
    {
        if (string.Equals(pack.Launch.Default, "store-handoff", StringComparison.Ordinal))
            return true;
        return StoreOf(pack) is { } store
            && string.Equals(
                pack.Launch.Default,
                $"{store.Kind}-handoff",
                StringComparison.Ordinal);
    }

    /// <summary>The registered integration for the pack's store, or null when no provider is
    /// installed for the declared store kind.</summary>
    public IStoreIntegration? StoreIntegration(GamePack pack)
    {
        ArgumentNullException.ThrowIfNull(pack);
        return StoreOf(pack) is { } store ? _stores.Find(store.Kind) : null;
    }

    /// <summary>The store display name, or the declared kind when no adapter is installed.</summary>
    public string StoreName(GamePack pack)
    {
        var store = StoreOf(pack);
        if (store is null)
            return "the store";
        return _stores.Find(store.Kind)?.DisplayName ?? store.Kind;
    }

    /// <summary>Finds the pack's app through its store integration. Discovery is batched per store
    /// kind and cached briefly so a status batch never scans once per pack.</summary>
    public StoreApp? FindStoreApp(GamePack pack)
    {
        ArgumentNullException.ThrowIfNull(pack);
        return StoreOf(pack) is { } store
            ? FindStoreApp(store.Kind, store.AppId.Value)
            : null;
    }

    public StoreApp? FindStoreApp(string storeKind, string appId)
    {
        if (string.IsNullOrWhiteSpace(storeKind) || string.IsNullOrWhiteSpace(appId))
            return null;
        var integration = _stores.Find(storeKind);
        if (integration is null)
            return null;
        EnsureStoreDiscovery(integration);
        lock (_storeGate)
        {
            if (_storeDiscovery.TryGetValue(storeKind, out var cached))
            {
                if (cached.Apps.TryGetValue(appId, out var app))
                    return app;
                if (_storeIdsByKind.TryGetValue(storeKind, out var known)
                    && known.Contains(appId, StringComparer.Ordinal))
                {
                    return null;
                }
            }
        }
        try
        {
            return integration.FindApp(appId);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return null;
        }
    }

    private void EnsureStoreDiscovery(IStoreIntegration integration)
    {
        string[] ids = _storeIdsByKind.TryGetValue(integration.Kind, out var known)
            ? known
            : [];
        lock (_storeGate)
        {
            var now = DateTimeOffset.UtcNow;
            if (_storeDiscovery.TryGetValue(integration.Kind, out var cached)
                && now - cached.At <= StoreDiscoveryLifetime)
            {
                return;
            }
            IReadOnlyList<StoreApp> apps;
            try
            {
                apps = integration.Discover(ids);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                if (cached is not null)
                    return;
                apps = [];
            }
            var map = new Dictionary<string, StoreApp>(StringComparer.Ordinal);
            foreach (var app in apps)
            {
                if (!string.IsNullOrWhiteSpace(app.Id))
                    map[app.Id] = app;
            }
            _storeDiscovery[integration.Kind] = new StoreDiscovery(map, now);
        }
    }

    private static bool StoreAvailable(IStoreIntegration? integration)
    {
        if (integration is null)
            return false;
        try
        {
            return integration.IsAvailable;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return false;
        }
    }

    private static string? StoreRoot(IStoreIntegration? integration)
    {
        if (integration is null)
            return null;
        try
        {
            return integration.Root;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return null;
        }
    }

    public bool IsRunning(GamePack pack)
    {
        if (_processes is null || pack.Game.ProcessNames.Count == 0)
            return false;
        return ProcessProbe.IsRunning(_processes, pack.Game.ProcessNames);
    }

    /// <summary>Loader archives can arrive without Unix execute bits. A direct-script game
    /// needs its declared script executable; the owner already has read access.</summary>
    public static string? MakeLaunchScriptExecutable(GamePack pack, RecipePackStatus status)
    {
        ArgumentNullException.ThrowIfNull(pack);
        ArgumentNullException.ThrowIfNull(status);
        if (OperatingSystem.IsWindows()
            || string.IsNullOrWhiteSpace(pack.Launch.Script)
            || string.IsNullOrWhiteSpace(status.GameDirectory))
        {
            return null;
        }

        var script = Path.Combine(status.GameDirectory, pack.Launch.Script);
        if (!File.Exists(script))
            return script;
        try
        {
            var mode = File.GetUnixFileMode(script);
            File.SetUnixFileMode(script, mode
                | UnixFileMode.UserExecute
                | UnixFileMode.GroupExecute
                | UnixFileMode.OtherExecute);
            return null;
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException
            or PlatformNotSupportedException)
        {
            return script;
        }
    }

    /// <summary>The only Wine-prefix mutation a doorstop proxy needs under Proton. It is a no-op
    /// for native Linux launches and for loaders that do not use <c>winhttp.dll</c>.</summary>
    public WineDllOverrideResult? EnsureWineRuntime(GamePack pack, RecipePackStatus status)
    {
        ArgumentNullException.ThrowIfNull(pack);
        ArgumentNullException.ThrowIfNull(status);
        if (!OperatingSystem.IsLinux()
            || status.App is not { } app
            || !IsStoreHandoff(pack)
            || !pack.Loader.TopLevelFiles.Contains("winhttp.dll", StringComparer.OrdinalIgnoreCase))
        {
            return null;
        }

        var prefix = StoreIntegration(pack)?.CompatibilityPrefix(app);
        if (string.IsNullOrWhiteSpace(prefix))
            return null;
        try
        {
            return WineDllOverrides.Ensure(prefix, "winhttp", "native,builtin");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new WineDllOverrideResult(
                false, false, $"Could not prepare the Wine prefix: {exception.Message}");
        }
    }

    /// <summary>Removes only the override this launcher recorded; a manual value is left alone.</summary>
    public WineDllOverrideResult? RemoveWineRuntime(GamePack pack, RecipePackStatus status)
    {
        ArgumentNullException.ThrowIfNull(pack);
        ArgumentNullException.ThrowIfNull(status);
        if (!OperatingSystem.IsLinux()
            || status.App is not { } app
            || !IsStoreHandoff(pack)
            || !pack.Loader.TopLevelFiles.Contains("winhttp.dll", StringComparer.OrdinalIgnoreCase))
        {
            return null;
        }

        var prefix = StoreIntegration(pack)?.CompatibilityPrefix(app);
        if (string.IsNullOrWhiteSpace(prefix))
            return null;
        try
        {
            return WineDllOverrides.Remove(prefix, "winhttp");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new WineDllOverrideResult(
                false, false, $"Could not clean the Wine prefix: {exception.Message}");
        }
    }

    public string LayoutRoot(GamePack pack) =>
        LayoutRoot(pack.Game.StorageKey);

    public string LayoutRoot(string storageKey) =>
        Path.Combine(_paths.Data, storageKey);

    /// <summary>A cheap probe for the status projection: the store already reports the app
    /// installed, or this pack has a launcher layout from a loader/profile. It deliberately does
    /// not read loader files or profiles; the full inspection follows only for packs that pass.</summary>
    public bool HasLocalContent(GamePack pack)
    {
        ArgumentNullException.ThrowIfNull(pack);
        return HasLocalContent(pack.Game.StorageKey, pack);
    }

    public bool HasLocalContent(PackRegistration pack)
    {
        ArgumentNullException.ThrowIfNull(pack);
        if (Directory.Exists(LayoutRoot(pack.StorageKey)))
            return true;
        return pack.StoreKind is { } kind
            && pack.StoreId is { } storeId
            && FindStoreApp(kind, storeId) is { Installed: true };
    }

    private bool HasLocalContent(string storageKey, GamePack pack)
    {
        if (Directory.Exists(LayoutRoot(storageKey)))
            return true;
        return FindStoreApp(pack) is { Installed: true };
    }

    public LoaderLayout Layout(GamePack pack, StoreApp? app) => new(
        LayoutRoot(pack),
        string.IsNullOrWhiteSpace(app?.InstallDirectory) ? null : app.InstallDirectory);

    public LoaderInstaller Loader(GamePack pack, LoaderLayout layout)
    {
        ArgumentNullException.ThrowIfNull(pack);
        ArgumentNullException.ThrowIfNull(layout);
        var running = IsRunning(pack);
        var family = Vocabulary.Families.Find(pack.Loader.Primitive);
        var wrapper = pack.Loader.RootFolder
            ?? pack.Loader.Package.Name;
        // A missing provider must stay inspectable: derive the roots from the pack's own
        // allowlist rather than borrowing another family's defaults.
        var roots = (family?.BaseRoots ?? DerivedRoots(pack))
            .Concat(pack.Loader.ExtraRoots)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var merged = ContentProfiles.MergedPaths(layout);
        return new LoaderInstaller(
            layout,
            new LoaderOptions(
                pack.DisplayName,
                wrapper,
                pack.Loader.TopLevelFiles,
                pack.Loader.AllowedPaths,
                roots,
                pack.Loader.Launcher)
            {
                PreloaderRelativePath = family?.Preloader
                    ?? pack.Loader.AllowedPaths.FirstOrDefault()
                    ?? "loader",
                ConfigRelativePath = family?.ConfigRelativePath ?? string.Empty,
                IsGameRunning = () => running || IsRunning(pack),
                SealedRoots = SealedRoots(pack),
                IsManagedExtra = path => merged.Contains(path),
            });
    }

    private static string[] DerivedRoots(GamePack pack) =>
        (pack.Loader.AllowedPaths ?? [])
            .Where(path => path.Contains('/', StringComparison.Ordinal))
            .Select(path => path[..path.IndexOf('/', StringComparison.Ordinal)])
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    public IContentProfiles Profiles(
        GamePack pack,
        LoaderLayout layout,
        LoaderInstaller loader)
    {
        ArgumentNullException.ThrowIfNull(pack);
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(loader);
        var family = Vocabulary.Families.Find(pack.Loader.Primitive);
        var writer = new DirectProfileWriter(layout, SealedRoots(pack));
        // The family descriptor owns the profile shape. The neutral fallback keeps an
        // unregistered pack inspectable; effectful operations are refused by the vocabulary.
        var configRelativePath = family?.ConfigRelativePath;
        var config = string.IsNullOrWhiteSpace(configRelativePath)
            || string.IsNullOrWhiteSpace(layout.GameDirectory)
            ? null
            : Path.Combine(layout.GameDirectory, configRelativePath);
        var options = new ContentProfileOptions
        {
            ContentRoot = family?.ProfileContentRoot ?? string.Empty,
            ContentDirectories = family?.ProfileContentDirectories ?? ["content"],
            SeedWrites = config is not null && File.Exists(config) && configRelativePath is not null
                ? profile => [new ProfileFileWrite(
                    $"profiles/{profile}/{configRelativePath}",
                    File.ReadAllBytes(config))]
                : null,
            IsManagedContentDirectory = target =>
                ContentProfiles.IsLoaderManagedDirectory(layout, loader, target),
            MergeContent = family?.MergeProfileContent ?? false,
            IsLoaderOwnedFile = path =>
                ContentProfiles.IsLoaderManagedFile(layout, loader, path),
            ActivationWrites = family?.ActivationWrites,
        };
        return new ContentProfiles(
            layout,
            options,
            writer,
            isGameRunning: () => IsRunning(pack));
    }

    public RecipePackStatus Inspect(GamePack pack, CancellationToken ct = default) =>
        InspectContext(pack, ct).Status;

    /// <summary>Reads the pack status once and returns the objects the commands operate on, so a
    /// handler never rebuilds the same layout/loader/profile chain with a different failure
    /// filter.</summary>
    public RecipeContext InspectContext(GamePack pack, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(pack);
        ct.ThrowIfCancellationRequested();
        var integration = StoreIntegration(pack);
        var app = FindStoreApp(pack);
        var storeFound = integration is not null && StoreAvailable(integration);
        var storeRoot = storeFound ? StoreRoot(integration) : null;
        var layout = Layout(pack, app);
        var loader = Loader(pack, layout);
        var profiles = Profiles(pack, layout, loader);
        // A catalogue pack with no store install and no launcher layout has no loader files or
        // profiles to read. The no-id status lists every pack; walking three empty trees per
        // catalogue entry is the difference between a local-state read and a catalogue scan.
        var hasLocal = Directory.Exists(layout.LauncherRoot)
            || app is { Installed: true };
        var loaderState = hasLocal
            ? loader.Inspect()
            : new LoaderState(
                false, "No local loader installation.", null, 0, false, false, false);
        var allProfiles = hasLocal ? profiles.List() : [];
        var activeName = hasLocal ? profiles.ActiveName : null;
        var active = activeName is null
            ? null
            : allProfiles.FirstOrDefault(profile => string.Equals(
                profile.Name, activeName, StringComparison.Ordinal));
        var enabled = active?.Enabled ?? 0;
        var running = hasLocal && app is { Installed: true } && IsRunning(pack);
        var status = new RecipePackStatus(
            pack,
            storeFound,
            storeRoot,
            app is null ? null : app with { Running = running },
            loaderState,
            active,
            enabled,
            allProfiles.Count,
            running,
            layout.LauncherRoot,
            app?.InstallDirectory,
            Next(pack, integration, storeFound, app, loaderState, active, allProfiles, enabled));
        return new RecipeContext(status, layout, loader, profiles);
    }

    /// <summary>True only for an existing regular file: a directory, symbolic link or reparse
    /// point is never accepted as a launch target.</summary>
    internal static bool IsRegularFile(string path) =>
        File.Exists(path)
        && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0
        && new FileInfo(path).LinkTarget is null;

    /// <summary>The process environment a direct launch may inherit. The launcher's own environment
    /// is not copied: only platform display, locale, home and temp variables survive, plus the
    /// store identity the plan supplies. Loader/preload hooks (LD_PRELOAD, BASH_ENV, DYLD_*,
    /// PYTHONPATH and similar) never reach the game.</summary>
    public static IReadOnlyDictionary<string, string> SafeEnvironment(
        Func<string, string?>? read = null)
    {
        read ??= Environment.GetEnvironmentVariable;
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in SafeEnvironmentNames)
        {
            if (read(name) is { } value)
                values[name] = value;
        }
        return values;
    }

    /// <summary>Builds a direct, direct-script or loader launch without starting anything. The
    /// platform executable is chosen from the pack: an <c>.exe</c> on Windows, an extensionless
    /// binary elsewhere. With the loader installed, a declared script becomes the program and the
    /// game executable its first argument; a declared loader launcher becomes the program without
    /// an implicit game argument.</summary>
    internal static RecipeLaunchPlan? PlanDirect(
        GamePack pack,
        string? gameDirectory,
        bool loaderInstalled,
        IReadOnlyList<string>? arguments = null,
        IStoreIntegration? store = null,
        StoreApp? app = null)
    {
        ArgumentNullException.ThrowIfNull(pack);
        if (string.IsNullOrWhiteSpace(gameDirectory)
            || StoreOf(pack) is null
            || store is null
            || app is null)
        {
            return null;
        }
        var windows = OperatingSystem.IsWindows();
        var executable = pack.Game.Executables.FirstOrDefault(candidate =>
            windows
                ? candidate.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                : !candidate.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));
        var loader = loaderInstalled ? pack.Loader.Launcher : null;
        if (executable is null && string.IsNullOrEmpty(loader))
            return null;

        var extra = arguments ?? [];
        var environment = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, value) in store.LaunchEnvironment(app))
            environment[name] = value;
        var script = loaderInstalled ? pack.Launch.Script : null;
        if (!string.IsNullOrEmpty(script))
        {
            return new RecipeLaunchPlan(
                "direct-script",
                Path.Combine(gameDirectory, script),
                [executable!, .. extra],
                gameDirectory,
                environment);
        }
        if (!string.IsNullOrEmpty(loader))
        {
            return new RecipeLaunchPlan(
                "loader",
                Path.Combine(gameDirectory, loader),
                [.. extra],
                gameDirectory,
                environment);
        }
        return new RecipeLaunchPlan(
            "direct",
            Path.Combine(gameDirectory, executable!),
            [.. extra],
            gameDirectory,
            environment);
    }

    /// <summary>True when the loader's own files are present but no Rook manifest records them,
    /// so the loader may be a manual install rather than an absent loader.</summary>
    internal static bool IsUnmanagedLoader(LoaderState loader) =>
        !loader.Installed
        && loader.PreloaderPresent
        && loader.TopLevelPresent
        && !loader.ManifestPresent;

    /// <summary>Read-only prediction of whether an inactive profile could be activated without
    /// adopting foreign game files. It mirrors the profile primitive's activation checks once per
    /// status read so a surface never advertises a select-to-play target that would be refused.</summary>
    internal bool CanActivateGame(GamePack pack, RecipeContext context)
    {
        ArgumentNullException.ThrowIfNull(pack);
        ArgumentNullException.ThrowIfNull(context);
        var status = context.Status;
        if (!status.Installed
            || status.Running
            || context.Layout.GameDirectory is not { } game
            || !Directory.Exists(game))
        {
            return false;
        }
        try
        {
            var family = Vocabulary.Families.Find(pack.Loader.Primitive);
            var contentRoot = family?.ProfileContentRoot ?? string.Empty;
            IReadOnlyList<string> directories = family?.ProfileContentDirectories is { Count: > 0 } listed
                ? listed
                : ["content"];
            foreach (var directory in directories)
            {
                var target = Path.Combine(game, contentRoot, directory);
                if (IsLinkPath(target))
                    continue;
                if (File.Exists(target))
                    return false;
                if (Directory.Exists(target)
                    && Directory.EnumerateFileSystemEntries(target).Any()
                    && !ContentProfiles.IsLoaderManagedDirectory(
                        context.Layout, context.Loader, target))
                {
                    return false;
                }
            }
            return true;
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException
            or InvalidDataException
            or System.Text.Json.JsonException
            or ArgumentException
            or InvalidOperationException
            or PathSafetyException)
        {
            return false;
        }
    }

    /// <summary>Read-only check that one profile document is present and valid enough to
    /// activate; used before advertising a select-to-play route.</summary>
    internal static bool CanReadProfile(RecipeContext context, string profileName)
    {
        ArgumentNullException.ThrowIfNull(context);
        try
        {
            _ = context.Profiles.Read(profileName);
            return true;
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException
            or InvalidDataException
            or System.Text.Json.JsonException
            or ArgumentException
            or InvalidOperationException
            or PathSafetyException)
        {
            return false;
        }
    }

    private static bool IsLinkPath(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path))
        {
            return new DirectoryInfo(path).LinkTarget is not null
                || new FileInfo(path).LinkTarget is not null;
        }
        return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0
            || new DirectoryInfo(path).LinkTarget is not null
            || new FileInfo(path).LinkTarget is not null;
    }

    private static string Next(
        GamePack pack,
        IStoreIntegration? store,
        bool storeFound,
        StoreApp? app,
        LoaderState loader,
        ProfileSummary? active,
        IReadOnlyList<ProfileSummary> profiles,
        int enabled)
    {
        if (StoreOf(pack) is { } declared && store is null)
        {
            return $"Pack '{pack.Id}' names store kind '{declared.Kind}', but no store "
                + "integration provider is registered; install its provider module, then run: "
                + $"rl recipe status {pack.Id}";
        }
        if (!storeFound)
            return $"Start {store?.DisplayName ?? "the store"}, then run: rl recipe status {pack.Id}";
        if (app is not { Installed: true })
        {
            return $"Install {pack.DisplayName} in {store?.DisplayName ?? "the store"}, then run: "
                + $"rl recipe status {pack.Id}";
        }
        if (!loader.Installed)
            return $"rl recipe loader install {pack.Id} --allow-network --allow-write";
        if (active is null)
        {
            return profiles.Count == 0
                ? $"rl recipe profiles create {pack.Id} default --yes"
                : $"rl recipe profiles use {pack.Id} {profiles[0].Name} --yes";
        }
        if (enabled == 0)
            return $"rl recipe mods install {pack.Id} <package> --allow-network --allow-write";
        return $"rl recipe play {pack.Id} --allow-launch";
    }

    public async Task<RecipeInstallResult> InstallLoaderAsync(
        GamePack pack,
        bool force,
        bool allowNetwork,
        bool allowWrite,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(pack);
        if (EffectfulRefusal(pack) is { } refusal)
            return RecipeInstallResult.Refused(refusal);
        if (!allowNetwork || !allowWrite)
            return RecipeInstallResult.Refused(
                "Loader installation needs both --allow-network and --allow-write.");
        var status = Inspect(pack, ct);
        if (!status.Installed)
            return RecipeInstallResult.Refused(
                $"{pack.DisplayName} is not installed in {StoreName(pack)}.");
        if (status.Running)
            return RecipeInstallResult.Refused(
                $"{pack.DisplayName} is running. Close the game before installing the loader.");

        var client = CreateSource(pack);
        using var lease = client as IDisposable;
        var package = await client.GetVersionAsync(
            pack.Loader.Package.Owner,
            pack.Loader.Package.Name,
            pack.Loader.Package.Version,
            ct).ConfigureAwait(false);
        var download = await client.DownloadAsync(package, ct).ConfigureAwait(false);
        if (!string.Equals(
                download.Sha256, pack.Loader.Package.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            return RecipeInstallResult.Failed(
                $"The loader archive SHA-256 is {download.Sha256}; the pack pins "
                + $"{pack.Loader.Package.Sha256}. Nothing was installed.");
        }

        var layout = Layout(pack, status.App);
        var loader = Loader(pack, layout);
        var result = await loader.InstallAsync(download.Bytes, package.Version, force, ct)
            .ConfigureAwait(false);
        var warnings = new List<string>(result.Warnings);
        if (MakeLaunchScriptExecutable(pack, status) is { } scriptError)
            warnings.Add($"Could not make '{pack.Launch.Script}' executable: {scriptError}");
        if (EnsureWineRuntime(pack, status) is { } wine && (!wine.Succeeded || wine.Changed))
            warnings.Add("Wine runtime: " + wine.Detail);
        return new RecipeInstallResult(
            true,
            false,
            result.AlreadyInstalled
                ? "The loader was already installed."
                : $"Installed the loader ({result.Written} file(s), {result.Removed} removed).",
            warnings,
            result.State.Version);
    }

    public async Task<RecipeInstallResult> RemoveLoaderAsync(
        GamePack pack,
        bool allowWrite,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(pack);
        if (EffectfulRefusal(pack) is { } refusal)
            return RecipeInstallResult.Refused(refusal);
        if (!allowWrite)
            return RecipeInstallResult.Refused("Loader removal needs --allow-write.");
        var status = Inspect(pack, ct);
        if (!status.Loader.Installed)
            return new RecipeInstallResult(true, true, "The loader is not installed.", [], null);
        if (status.Running)
            return RecipeInstallResult.Refused(
                $"{pack.DisplayName} is running. Close the game before removing the loader.");
        var layout = Layout(pack, status.App);
        var loader = Loader(pack, layout);
        var result = await loader.RemoveAsync(ct).ConfigureAwait(false);
        var warnings = new List<string>(result.Warnings);
        if (RemoveWineRuntime(pack, status) is { } wine && (!wine.Succeeded || wine.Changed))
            warnings.Add("Wine runtime: " + wine.Detail);
        return new RecipeInstallResult(
            true,
            false,
            $"Removed {result.Deleted} loader file(s).",
            warnings,
            null);
    }

    /// <summary>The package source for one pack. The caller owns disposal; an injected factory is
    /// used unchanged.</summary>
    public IPackageSource CreateSource(GamePack pack)
    {
        ArgumentNullException.ThrowIfNull(pack);
        if (_sourceFactory is { } factory)
            return factory(pack);
        return Vocabulary.Sources.Open(pack.Source.Kind, pack.Source.Community)
            ?? throw new InvalidOperationException(
                $"Pack '{pack.Id}' names package source '{pack.Source.Kind}', but no package "
                + "source provider is registered for it.");
    }

    /// <summary>The source descriptor one pack selects, or null when its provider is absent.</summary>
    public PackageSourceDescriptor? SourceDescriptor(GamePack pack)
    {
        ArgumentNullException.ThrowIfNull(pack);
        return Vocabulary.Source(pack);
    }

    /// <summary>The registered loader descriptor for one pack, or null.</summary>
    public LoaderFamily? LoaderFamily(GamePack pack)
    {
        ArgumentNullException.ThrowIfNull(pack);
        return Vocabulary.Families.Find(pack.Loader.Primitive);
    }

    /// <summary>The config roots the pack's loader family owns, or empty when it is absent.</summary>
    public IReadOnlyList<string> ConfigRoots(GamePack pack) =>
        LoaderFamily(pack)?.ConfigRoots ?? [];

    /// <summary>The display label of the pack's loader family, or a neutral fallback.</summary>
    public string LoaderLabel(GamePack pack) =>
        LoaderFamily(pack)?.Label ?? "loader";

    /// <summary>The canonical lowercase loader token published as the standard instance fact and
    /// matched by diagnostics rule-pack loader filters. The display label stays in
    /// <c>loaderSummary</c>.</summary>
    public string LoaderToken(GamePack pack) =>
        (LoaderFamily(pack)?.Primitive ?? pack.Loader.Primitive).ToLowerInvariant();

    /// <summary>The game's own user-data roots, computed from the pack's semantic storage anchors.
    /// They are sealed against every loader and profile write and never accepted from a pack as an
    /// absolute path.</summary>
    public IReadOnlyList<string> SealedRoots(GamePack pack)
    {
        if (pack.Storage is not { } storage)
            return [];
        try
        {
            return [LocalLow(storage.Company, storage.Product)];
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException
            or ArgumentException)
        {
            return [];
        }
    }

    private static string LocalLow(string company, string product)
    {
        var home = Environment.GetEnvironmentVariable("HOME")
            ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(home))
            throw new IOException("The current user's home directory is unavailable.");
        if (OperatingSystem.IsWindows())
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var parent = string.IsNullOrWhiteSpace(local)
                ? Path.Combine(home, "AppData")
                : Path.GetDirectoryName(local) ?? Path.Combine(home, "AppData");
            return Path.GetFullPath(Path.Combine(parent, "LocalLow", company, product));
        }
        if (OperatingSystem.IsMacOS())
            return Path.GetFullPath(Path.Combine(
                home, "Library", "Application Support", $"unity.{company}.{product}"));
        var config = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        if (string.IsNullOrWhiteSpace(config))
            config = Path.Combine(home, ".config");
        return Path.GetFullPath(Path.Combine(config, "unity3d", company, product));
    }

    public HttpClient Http => _http;

    public ProductPaths Paths => _paths;

    /// <summary>The cached file a surface may draw for this pack, or null when the pack ships no
    /// art or the cache cannot be written. The bytes are the signed pack bytes; a digest mismatch
    /// is repaired from the pack rather than trusted from the cache.</summary>
    public ImageRef? Art(GamePack pack)
    {
        if (pack.Art is not { } art)
            return null;
        try
        {
            var bytes = Convert.FromBase64String(art.Data);
            var directory = Path.Combine(_paths.Cache, "pack-art");
            var fileName = $"{pack.Id}-{art.Sha256}.png";
            var path = Path.Combine(directory, fileName);
            if (new DirectoryInfo(directory).LinkTarget is not null)
                return null;
            var linked = new FileInfo(path).LinkTarget is not null;
            if (linked
                || !File.Exists(path)
                || !string.Equals(
                    AtomicFile.Sha256File(path), art.Sha256, StringComparison.Ordinal))
            {
                using var set = new ConfinedFileSet(directory);
                set.Write(fileName, bytes);
                set.Commit();
            }
            return new ImageRef(ImageRole.Icon, path) { FallbackSeed = pack.Id };
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException
            or FormatException
            or PathSafetyException)
        {
            return null;
        }
    }
}

internal sealed record RecipeInstallResult(
    bool Succeeded,
    bool WasRefused,
    string Detail,
    IReadOnlyList<string> Warnings,
    string? Version)
{
    public static RecipeInstallResult Refused(string detail) =>
        new(false, true, detail, [], null);

    public static RecipeInstallResult Failed(string detail) =>
        new(false, false, detail, [], null);
}

/// <summary>The live card source: one card per valid pack, re-read from local state on every
/// platform read.</summary>
internal sealed class RecipeGameStatusProvider(RecipeRuntime runtime) : IGameStatusProvider
{
    public async Task<IReadOnlyList<IGameStatus>> ListAsync(CancellationToken ct = default)
    {
        var games = new List<IGameStatus>();
        foreach (var registration in runtime.Registrations)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                // Status is an action list, not a catalogue: a pack with no store install and no
                // launcher layout cannot have a next step yet. `rl recipe catalog` still lists it.
                if (!runtime.HasLocalContent(registration))
                    continue;
                games.Add(new RecipeGameStatus(runtime, runtime.RequirePack(registration.Id)));
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // One unreadable pack must not hide every other card. The failed pack keeps a
                // diagnostic card so the surface can name what is wrong and the family survives.
                games.Add(RecipeGameStatus.Failed(registration, exception.Message));
            }
        }
        await Task.CompletedTask.ConfigureAwait(false);
        return games;
    }
}

/// <summary>One pack's card. It composes the same status read the commands use, so the GUI and
/// terminal cannot disagree about what is installed.</summary>
internal sealed class RecipeGameStatus(RecipeRuntime runtime, GamePack pack)
    : IGameStatus, IDiagnostics, IGameVerify, IContentGame, IContentEdit, IContentApply,
      IContentUpdate, IBackupGame, ICaptureSource, IContentConflictKindSource,
      IGameTargetSwitch, IGameTargetLifecycle
{
    /// <summary>The workspace shape a recipe pack presents: named profiles arranged compactly,
    /// content first, with the loader name and enabled count as readable subtitles.</summary>
    internal static readonly GameWorkspaceLayout WorkspaceLayout =
        new("Profiles", GameTargetKind.Profile)
        {
            Shelf = GameShelfStyle.Compact,
            Catalog = GameShelfStyle.Compact,
            Emblem = GameEmblemStyle.Layers,
            Pages =
            [
                GameWorkspacePage.Content,
                GameWorkspacePage.Targets,
                GameWorkspacePage.Extensions,
                GameWorkspacePage.Advanced,
            ],
            SubtitleKeys = ["loaderSummary", "enabledSummary"],
        };

    internal static string EnabledSummary(int enabled) => enabled switch
    {
        <= 0 => "No mods",
        1 => "1 mod",
        _ => $"{enabled} mods",
    };

    public string Id => pack.EcosystemId;

    public string DisplayName => pack.DisplayName;

    /// <inheritdoc />
    public string GameId => Id;

    /// <inheritdoc />
    public ContentConflictKindMap ConflictKindMap => RecipeConflictKinds.Map;

    public async Task<GameStatus> InspectAsync(CancellationToken ct = default)
    {
        if (_failure is { } failure)
            return Failure(Id, DisplayName, failure);
        try
        {
            var context = runtime.InspectContext(pack, ct);
            return Inspect(pack, context);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return Failure(Id, DisplayName, exception.Message);
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<DiagnosticSource>> ListSourcesAsync(
        string instanceId,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (_failure is not null
            || !RecipeContent.IsKnownInstance(runtime, pack, instanceId))
            return [];
        try
        {
            var status = runtime.Inspect(pack, ct);
            return RecipeDiagnostics.Sources(runtime, pack, status.GameDirectory);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return [];
        }
    }

    /// <inheritdoc />
    public async Task<DiagnosticReport> DiagnoseAsync(
        DiagnosticRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();
        var instanceId = RecipeContent.NormalizeInstanceId(request.InstanceId);
        if (_failure is { } failure)
        {
            return new DiagnosticReport(
                Id,
                instanceId,
                DateTimeOffset.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                [],
                [failure]);
        }
        if (!RecipeContent.IsKnownInstance(runtime, pack, request.InstanceId))
        {
            return new DiagnosticReport(
                Id,
                instanceId,
                DateTimeOffset.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                [],
                []);
        }
        var status = runtime.Inspect(pack, ct);
        return await RecipeDiagnostics.DiagnoseAsync(
                runtime,
                pack,
                request,
                status.GameDirectory,
                status.Loader.Installed,
                status.Installed,
                ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<GameVerifyResult> VerifyAsync(
        string? instanceId,
        CancellationToken ct = default)
    {
        if (_failure is { } failure)
            return Task.FromResult(UnreadableResult(instanceId, failure));
        return RecipeVerify.VerifyAsync(runtime, pack, instanceId, ct);
    }

    /// <inheritdoc />
    public Task<GameVerifyResult> RepairAsync(
        GameRepairRequest request,
        IProgress<GameUpdateProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_failure is { } failure)
            return Task.FromResult(UnreadableResult(request.InstanceId, failure));
        return RecipeVerify.RepairAsync(runtime, pack, request, progress, ct);
    }

    /// <inheritdoc />
    public ContentEditView Edits => new(
        Enabled: true,
        Order: true,
        Sort: true);

    /// <inheritdoc />
    public Task<IReadOnlyList<ContentProfile>> ListProfilesAsync(
        CancellationToken ct = default) =>
        RecipeContent.ListProfilesAsync(runtime, pack, _failure, ct);

    /// <inheritdoc />
    public Task<IReadOnlyList<ContentPackage>> SearchAsync(
        ContentQuery query,
        CancellationToken ct = default) =>
        RecipeContent.SearchAsync(runtime, pack, query, _failure, ct);

    /// <inheritdoc />
    public Task<ContentResolution> ResolveAsync(
        ContentPlanRequest request,
        CancellationToken ct = default) =>
        RecipeContent.ResolveAsync(runtime, pack, request, _failure, ct);

    /// <inheritdoc />
    public Task<ContentApplyResult> ApplyAsync(
        ContentApplyRequest request,
        IProgress<ContentApplyProgress>? progress,
        CancellationToken ct = default) =>
        RecipeContent.ApplyAsync(runtime, pack, request, progress, _failure, ct);

    /// <inheritdoc />
    public Task<ContentProfile> SetEnabledAsync(
        ContentToggleRequest request,
        CancellationToken ct = default) =>
        RecipeContent.SetEnabledAsync(runtime, pack, request, _failure, ct);

    /// <inheritdoc />
    public Task<ContentProfile> ReorderAsync(
        ContentOrderRequest request,
        CancellationToken ct = default) =>
        RecipeContent.ReorderAsync(runtime, pack, request, _failure, ct);

    /// <inheritdoc />
    public Task<ContentProfile> SortAsync(
        ContentSortRequest request,
        CancellationToken ct = default) =>
        RecipeContent.SortAsync(runtime, pack, request, _failure, ct);

    /// <inheritdoc />
    public Task<ContentUpdateCheck> CheckAsync(
        string? instanceId,
        CancellationToken ct = default) =>
        RecipeContent.CheckUpdateAsync(runtime, pack, instanceId, _failure, ct);

    /// <inheritdoc />
    public Task<ContentUpdateResult> ApplyAsync(
        ContentUpdateApplyRequest request,
        IProgress<ContentUpdateProgress>? progress = null,
        CancellationToken ct = default) =>
        RecipeContent.ApplyUpdateAsync(runtime, pack, request, progress, _failure, ct);

    /// <inheritdoc />
    public Task<IReadOnlyList<BackupSet>> DescribeBackupAsync(
        CancellationToken ct = default) =>
        Task.FromResult(RecipeContent.BackupSets(runtime, pack, _failure, ct));

    /// <inheritdoc />
    public Task<BackupRestoreResult> RestoreAsync(
        BackupRestoreContext context,
        CancellationToken ct = default) =>
        Task.FromResult(RecipeContent.Restore(context));

    /// <inheritdoc />
    public Task<IReadOnlyList<CaptureRoot>> ListRootsAsync(
        CaptureSourceRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Task.FromResult(
            RecipeContent.CaptureRoots(runtime, pack, request.InstanceId, _failure, ct));
    }

    /// <inheritdoc />
    public Task<GameTarget> SelectTargetAsync(
        string targetId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetId);
        ct.ThrowIfCancellationRequested();
        if (_failure is { } failure)
            throw new GameTargetException(GameTargetErrorCodes.SelectFailed, failure);
        try
        {
            var context = runtime.InspectContext(pack, ct);
            if (RecipeContent.IsInstallAlias(targetId))
            {
                if (context.Status.ActiveProfile is { } active)
                {
                    throw new GameTargetException(
                        GameTargetErrorCodes.NoSwitch,
                        $"The install alias is not selectable while profile '{active.Name}' is "
                        + "active.");
                }
                var alias = CurrentTargets(pack, context, ct)
                    .FirstOrDefault(target => string.Equals(
                        target.Id, ContentInstanceIds.Single, StringComparison.Ordinal))
                    ?? throw new GameTargetException(
                        GameTargetErrorCodes.NoTarget,
                        $"'{DisplayName}' has no install alias target.");
                return Task.FromResult(alias);
            }
            if (!RecipeContent.TryParseInstanceTarget(
                    pack,
                    targetId,
                    out var profileName,
                    out _,
                    out var parseError)
                || profileName is null)
            {
                throw new GameTargetException(
                    GameTargetErrorCodes.NoTarget,
                    string.IsNullOrWhiteSpace(parseError)
                        ? $"'{DisplayName}' has no profile target '{targetId}'."
                        : parseError);
            }
            var profiles = context.Profiles;
            var profile = profiles.List().FirstOrDefault(candidate => string.Equals(
                candidate.Name, profileName, StringComparison.Ordinal));
            if (profile is null)
            {
                throw new GameTargetException(
                    GameTargetErrorCodes.NoTarget,
                    $"Profile '{profileName}' does not exist for pack '{pack.Id}'.");
            }
            if (runtime.EffectfulRefusal(pack) is { } refusal)
                throw new GameTargetException(GameTargetErrorCodes.SelectFailed, refusal);
            if (runtime.IsRunning(pack))
            {
                throw new GameTargetException(
                    GameTargetErrorCodes.SelectFailed,
                    "The game is running. Close the game before switching profiles.");
            }
            try
            {
                profiles.Activate(profile.Name, adopt: false);
            }
            catch (Exception exception) when (exception is IOException
                or InvalidDataException
                or InvalidOperationException
                or FileNotFoundException
                or UnauthorizedAccessException)
            {
                throw new GameTargetException(
                    GameTargetErrorCodes.SelectFailed,
                    exception.Message);
            }
            var expectedId = RecipeContent.CanonicalInstanceId(pack, profile.Name);
            return Task.FromResult(
                CurrentTargets(pack, runtime.InspectContext(pack, ct), ct)
                    .FirstOrDefault(target => string.Equals(
                        target.Id, expectedId, StringComparison.Ordinal))
                ?? throw new GameTargetException(
                    GameTargetErrorCodes.SelectFailed,
                    $"Profile '{profile.Name}' was activated but its target was not found."));
        }
        catch (GameTargetException)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            throw new GameTargetException(GameTargetErrorCodes.SelectFailed, exception.Message);
        }
    }

    /// <inheritdoc />
    public async Task<GameTarget> CreateTargetAsync(
        GameTargetCreateRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();
        if (_failure is { } failure)
            throw new GameTargetException(GameTargetErrorCodes.CreateFailed, failure);
        var name = request.Name?.Trim() ?? string.Empty;
        if (name.Length == 0)
        {
            throw new GameTargetException(
                GameTargetErrorCodes.NoCreate,
                "A profile name is required.");
        }
        if (request.Kind != GameTargetKind.Profile)
        {
            throw new GameTargetException(
                GameTargetErrorCodes.NoCreate,
                "Recipes creates profiles only.");
        }
        if (request.Options is { Count: > 0 } options)
        {
            var key = options.Keys.FirstOrDefault() ?? string.Empty;
            throw new GameTargetException(
                GameTargetErrorCodes.NoCreate,
                $"Recipe profiles accept no creation options; unknown option '{key}'.");
        }
        try
        {
            ContentProfiles.ValidateName(name);
        }
        catch (ArgumentException exception)
        {
            throw new GameTargetException(GameTargetErrorCodes.NoCreate, exception.Message);
        }
        if (runtime.EffectfulRefusal(pack) is { } refusal)
            throw new GameTargetException(GameTargetErrorCodes.CreateFailed, refusal);
        try
        {
            var context = runtime.InspectContext(pack, ct);
            // The profile primitive seeds only launcher-owned files; it does not require the game
            // or loader to be installed and never touches the game directory.
            var key = name;
            if (request.Source is null)
                context.Profiles.Create(name);
            else
            {
                if (runtime.IsRunning(pack) || context.Profiles is not ContentProfiles profiles)
                    throw new InvalidOperationException("Close the game before editing profiles.");
                var source = profiles.List().SingleOrDefault(profile =>
                    RecipeContent.CanonicalInstanceId(pack, profile.Name) == request.Source.TargetId)
                    ?? throw new InvalidOperationException("The selected profile no longer exists.");
                var document = profiles.Read(source.Name);
                switch (request.Source.Action)
                {
                    case GameTargetCapabilities.Rename:
                        profiles.Save(document with { DisplayName = name });
                        key = source.Name;
                        break;
                    case GameTargetCapabilities.Duplicate:
                        var archive = RecipeProfileArchive.Capture(pack, source.Name, document, context.Layout);
                        var errors = archive.Validate(pack.Id, pack.Family, name);
                        if (errors.Count != 0)
                            throw new InvalidDataException(string.Join("; ", errors));
                        var writes = archive.DecodeFiles().Select(file =>
                            new ProfileFileWrite($"profiles/{name}/{file.Path}", file.Bytes)).ToArray();
                        await profiles.ImportFilesAsync(name, document with { Name = name, DisplayName = null },
                            writes, overwrite: false, includeSeed: true, ct).ConfigureAwait(false);
                        break;
                    default:
                        throw new InvalidOperationException("Unknown profile action.");
                }
            }
            var expectedId = RecipeContent.CanonicalInstanceId(pack, key);
            return CurrentTargets(pack, runtime.InspectContext(pack, ct), ct)
                    .FirstOrDefault(target => string.Equals(
                        target.Id, expectedId, StringComparison.Ordinal))
                ?? throw new GameTargetException(
                    GameTargetErrorCodes.CreateFailed,
                    $"Profile '{name}' was saved but its target was not found.");
        }
        catch (GameTargetException)
        {
            throw;
        }
        catch (Exception exception) when (exception is IOException
            or InvalidDataException
            or InvalidOperationException
            or UnauthorizedAccessException)
        {
            throw new GameTargetException(GameTargetErrorCodes.CreateFailed, exception.Message);
        }
    }

    /// <inheritdoc />
    public Task DeleteTargetAsync(string targetId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (_failure is not null || runtime.EffectfulRefusal(pack) is not null || runtime.IsRunning(pack))
            throw new GameTargetException(GameTargetErrorCodes.NoDelete, "Profile deletion is unavailable.");
        var profiles = runtime.InspectContext(pack, ct).Profiles;
        var profile = profiles.List().FirstOrDefault(candidate => !candidate.Active
            && RecipeContent.CanonicalInstanceId(pack, candidate.Name) == targetId)
            ?? throw new GameTargetException(GameTargetErrorCodes.NoDelete, "Choose an inactive profile.");
        profiles.Delete(profile.Name);
        return Task.CompletedTask;
    }

    private GameVerifyResult UnreadableResult(string? instanceId, string message) =>
        new(
            Id,
            string.IsNullOrWhiteSpace(instanceId) ? ContentInstanceIds.Single : instanceId,
            Complete: false,
            Checked: 0,
            Missing: 0,
            Repaired: 0,
            "The pack could not be read, so its install was not verified.")
        {
            Findings =
            [
                new GameVerifyFinding("unreadable", message),
            ],
            Warnings = [message],
            ChecksKind = "files",
        };

    internal static RecipeGameStatus Failed(GamePack pack, string message) =>
        new(pack, runtime: null!, message);

    internal static RecipeGameStatus Failed(PackRegistration pack, string message) =>
        new(new GamePack
        {
            Id = pack.Id,
            DisplayName = pack.DisplayName,
            Family = pack.Family,
        }, runtime: null!, message);

    private RecipeGameStatus(GamePack pack, RecipeRuntime runtime, string failure)
        : this(runtime, pack) => _failure = failure;

    private readonly string? _failure;

    private static readonly string[] LegacyTargetCapabilities =
    [
        GameTargetCapabilities.Content,
        GameTargetCapabilities.Diagnostics,
        GameTargetCapabilities.Backup,
        GameTargetCapabilities.Capture,
    ];

    private static readonly string[] LegacyTargetCapabilitiesWithLaunch =
    [
        GameTargetCapabilities.Content,
        GameTargetCapabilities.Diagnostics,
        GameTargetCapabilities.Backup,
        GameTargetCapabilities.Capture,
        GameTargetCapabilities.Launch,
    ];

    private static readonly string[] RecipeProfileTargetCapabilities =
    [
        GameTargetCapabilities.Rename,
        GameTargetCapabilities.Duplicate,
        GameTargetCapabilities.Share,
        GameTargetCapabilities.Content,
        GameTargetCapabilities.Diagnostics,
        GameTargetCapabilities.Backup,
        GameTargetCapabilities.Capture,
    ];

    private static readonly string[] RecipeProfileTargetCapabilitiesWithLaunch =
    [
        .. RecipeProfileTargetCapabilities,
        GameTargetCapabilities.Launch,
    ];

    private static readonly string[] VanillaTargetCapabilities =
    [
        GameTargetCapabilities.Launch,
    ];

    private GameStatus Inspect(GamePack pack, RecipeContext context)
    {
        if (_failure is not null)
            return Failure(Id, DisplayName, _failure);
        var status = context.Status;
        var profileStore = context.Profiles;
        var declaredStore = RecipeRuntime.StoreOf(pack);
        var store = runtime.StoreIntegration(pack);
        var storeKind = declaredStore?.Kind;
        var storeId = declaredStore?.AppId.Value ?? string.Empty;
        var storeName = store?.DisplayName ?? storeKind ?? "the store";
        var steps = new List<ReadinessStep>();
        if (storeKind is not null)
        {
            steps.Add(store is null
                ? new ReadinessStep(
                    $"No {storeKind} store provider",
                    false,
                    "Install the store provider module.")
                : new ReadinessStep($"{storeName} detected", status.StoreFound, null));
        }
        steps.AddRange(
        [
            new ReadinessStep($"{pack.DisplayName} installed", status.Installed,
                status.Installed ? null : $"rl recipe status {pack.Id}"),
            new ReadinessStep($"{runtime.LoaderLabel(pack)} installed", status.Loader.Installed,
                status.Loader.Installed
                    ? null
                    : $"rl recipe loader install {pack.Id} --allow-network --allow-write"),
            new ReadinessStep(
                status.ActiveProfile is { } activeProfile
                    ? $"Profile active: {activeProfile.Name}"
                    : "Profile active",
                status.ActiveProfile is not null,
                status.ActiveProfile is not null
                    ? null
                    : $"rl recipe profiles use {pack.Id} default --yes"),
        ]);
        var summary = storeKind is not null && store is null
            ? $"No store integration is registered for store kind '{storeKind}'."
            : !status.StoreFound
                ? $"{storeName} was not found; this pack is installed and launched through "
                    + $"{storeName}."
                : !status.Installed
                    ? $"{storeName} found; {pack.DisplayName} is not installed"
                    : !status.Loader.Installed
                        ? RecipeRuntime.IsUnmanagedLoader(status.Loader)
                            ? $"{pack.DisplayName} is installed; {runtime.LoaderLabel(pack)} is not "
                                + "Rook-managed"
                            : $"{pack.DisplayName} is installed; {runtime.LoaderLabel(pack)} is not "
                                + "installed"
                        : status.ActiveProfile is null
                            ? $"{runtime.LoaderLabel(pack)} is installed; no profile is active"
                            : $"Ready; {status.EnabledMods} package(s) enabled in "
                                + $"'{status.ActiveProfile.Name}'"
                                + (status.Running ? " (game running)" : string.Empty);
        string[] externalStores = storeKind is null ? [] : [storeKind];
        GameExternalIdentity? externalIdentity = store is not null
            && !string.IsNullOrWhiteSpace(storeId)
                ? store.ExternalIdentity(storeId)
                : null;
        var art = runtime.Art(pack);
        var instanceFacts = InstanceFacts(pack, status);
        var instanceViews = new[]
        {
            InstanceView(pack, status, instanceFacts, art),
        };
        var profileList = profileStore.List();
        var targets = BuildTargets(pack, context, profileList, instanceViews[0], instanceFacts);
        var ready = targets.Any(target =>
            target.Active
            && target.Installed
            && target.HasCapability(GameTargetCapabilities.Launch));
        var facts = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["source"] = GameCardSources.Recipe,
            ["kind"] = "recipe",
            ["storeKind"] = storeKind ?? string.Empty,
            ["storeId"] = storeId,
            ["packId"] = pack.Id,
            ["packVersion"] = pack.Version,
            ["family"] = pack.Family,
            ["launchModes"] = string.Join(",", pack.Launch.Modes),
            ["loaderIntegrity"] = status.Loader.Integrity.ToString().ToLowerInvariant(),
            ["loader"] = runtime.LoaderToken(pack),
            ["loaderSummary"] = runtime.LoaderLabel(pack),
            ["loaderVersion"] = status.Loader.Version ?? string.Empty,
            ["profile"] = status.ActiveProfile?.Name ?? string.Empty,
            ["enabledMods"] = status.EnabledMods.ToString(CultureInfo.InvariantCulture),
            ["enabledSummary"] = EnabledSummary(status.EnabledMods),
        };
        if (art is { Source.Length: > 0 } artwork)
            facts["artwork"] = artwork.Source;
        return new GameStatus(
            Id,
            DisplayName,
            ready,
            summary,
            steps,
            status.Next)
        {
            Instances = instanceViews,
            Targets = targets,
            SelectedInstanceId = ContentInstanceIds.Single,
            Capabilities = new GameCapabilities
            {
                HasMods = true,
                Workspace = WorkspaceLayout,
                ManagesInstall = false,
                CanLaunch = true,
                SupervisesProcess = pack.Launch.Default is "direct" or "direct-script" or "loader",
                ExternalStores = externalStores,
                ContributesInstances = true,
                UsesAccounts = false,
            },
            InstallState = status.Installed
                ? LauncherGameInstallState.Installed
                : status.App?.InstallState
                    ?? (storeKind is null
                        ? LauncherGameInstallState.NotInstalled
                        : store is null
                            ? LauncherGameInstallState.Unavailable
                            : LauncherGameInstallState.NotInstalled),
            InstallDetail = store?.DescribeInstall(status.App),
            InstallEvidence = store is null || status.App is null
                ? null
                : new LauncherGameInstallEvidence(
                    store.InstallEvidenceKind,
                    status.App.BuildId,
                    status.App.UpdatedAt),
            OwningStore = storeKind,
            Source = GameCardSources.Recipe,
            Kind = "recipe",
            ExternalIdentity = externalIdentity,
            SelectedSubject = status.ActiveProfile is { Name: var name }
                ? new GameSubjectRef("recipe:profile", name, name)
                : null,
            Facts = facts,
            Image = art,
        };
    }

    private Dictionary<string, string> InstanceFacts(GamePack pack, RecipePackStatus status)
    {
        var declaredStore = RecipeRuntime.StoreOf(pack);
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["loader"] = runtime.LoaderToken(pack),
            ["loaderSummary"] = runtime.LoaderLabel(pack),
            ["side"] = "client",
            ["loaderVersion"] = status.Loader.Version ?? string.Empty,
            ["packVersion"] = pack.Version,
            ["profile"] = status.ActiveProfile?.Name ?? string.Empty,
            ["enabledMods"] = status.EnabledMods.ToString(CultureInfo.InvariantCulture),
            ["enabledSummary"] = EnabledSummary(status.EnabledMods),
            ["storeKind"] = declaredStore?.Kind ?? string.Empty,
            ["storeId"] = declaredStore?.AppId.Value ?? string.Empty,
        };
    }

    private static LauncherInstanceView InstanceView(
        GamePack pack,
        RecipePackStatus status,
        IReadOnlyDictionary<string, string> facts,
        ImageRef? art) =>
        new(
            ContentInstanceIds.Single,
            pack.DisplayName,
            pack.EcosystemId,
            pack.Version,
            Selected: true,
            Installed: status.Installed,
            PendingInstall: false,
            AccountId: null)
        {
            Facts = facts,
            Image = art,
        };

    private GameTarget[] BuildTargets(
        GamePack pack,
        RecipeContext context,
        IReadOnlyList<ProfileSummary> profileList,
        LauncherInstanceView legacyView,
        IReadOnlyDictionary<string, string> legacyFacts)
    {
        var status = context.Status;
        var canLaunch = RecipeInstallLaunch.CanLaunchCore(runtime, pack, status) is not null;
        var ordered = profileList
            .OrderByDescending(profile => profile.Active)
            .ThenBy(profile => profile.Name, StringComparer.Ordinal)
            .ToArray();
        var aliasLaunchable = false;
        if (canLaunch)
        {
            if (status.ActiveProfile is { } active)
            {
                aliasLaunchable = RecipeInstallLaunch.CanLaunchProfileCore(
                    runtime, pack, status, active) is not null;
            }
            else if (ordered.Length == 0)
            {
                aliasLaunchable = true;
            }
        }
        var targets = new List<GameTarget>(ordered.Length + 2);
        var canActivateGame = runtime.CanActivateGame(pack, context);
        foreach (var profile in ordered)
            targets.Add(BuildProfileTarget(pack, context, profile, canActivateGame));

        var vanillaLaunchable = RecipeInstallLaunch.CanLaunchVanillaCore(runtime, pack, status)
            is not null;
        targets.Add(BuildVanillaTarget(pack, status, profileList.Count, vanillaLaunchable));

        var aliasFacts = new Dictionary<string, string>(legacyFacts, StringComparer.Ordinal);
        if (aliasLaunchable)
        {
            aliasFacts["launch.kind"] = RecipeInstallLaunch.Kind;
            aliasFacts["launch.subject"] = RecipeInstallLaunch.InstallSubject(pack);
        }
        var legacy = GameTargetProjection.FromInstance(
            legacyView,
            DisplayName,
            aliasLaunchable ? LegacyTargetCapabilitiesWithLaunch : LegacyTargetCapabilities,
            new GameTargetRules(
                CanSelect: true,
                CanCreate: true,
                CanDelete: false,
                RequiresClosedGame: false,
                AllowsAutoApply: true)) with
        {
            // The single install alias stays the one legacy identity, but is never the active
            // choice while a named profile is active; the desktop picks the active profile.
            Active = status.ActiveProfile is null,
            Facts = aliasFacts,
        };
        targets.Add(legacy);
        return targets.ToArray();
    }

    private GameTarget BuildVanillaTarget(
        GamePack pack,
        RecipePackStatus status,
        int profileCount,
        bool launchable)
    {
        var declaredStore = RecipeRuntime.StoreOf(pack);
        var facts = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["launch.mode"] = "builtin",
            ["loader"] = "vanilla",
            ["loaderSummary"] = "Vanilla",
            ["side"] = "client",
            ["packVersion"] = pack.Version,
            ["enabledMods"] = "0",
            ["enabledSummary"] = EnabledSummary(0),
            ["storeKind"] = declaredStore?.Kind ?? string.Empty,
            ["storeId"] = declaredStore?.AppId.Value ?? string.Empty,
        };
        if (launchable)
        {
            facts["launch.kind"] = RecipeInstallLaunch.Kind;
            facts["launch.subject"] = RecipeInstallLaunch.VanillaSubject(pack);
        }
        return new GameTarget(
            Id,
            DisplayName,
            RecipeContent.VanillaTargetId,
            "Vanilla",
            GameTargetKind.Global,
            GameTargetIsolation.GlobalMutation,
            pack.Version,
            0,
            Active: status.ActiveProfile is null,
            Installed: status.Installed)
        {
            Detail = "No mods",
            Facts = facts,
            Capabilities = launchable ? VanillaTargetCapabilities : Array.Empty<string>(),
            Rules = new GameTargetRules(
                CanSelect: false,
                CanCreate: profileCount == 0,
                CanDelete: false,
                RequiresClosedGame: false,
                AllowsAutoApply: false),
        };
    }

    private GameTarget BuildProfileTarget(
        GamePack pack,
        RecipeContext context,
        ProfileSummary profile,
        bool canActivateGame)
    {
        var status = context.Status;
        var declaredStore = RecipeRuntime.StoreOf(pack);
        var facts = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["loader"] = runtime.LoaderToken(pack),
            ["loaderSummary"] = runtime.LoaderLabel(pack),
            ["side"] = "client",
            ["loaderVersion"] = status.Loader.Version ?? string.Empty,
            ["packVersion"] = pack.Version,
            ["profile"] = profile.Name,
            ["enabledMods"] = profile.Enabled.ToString(CultureInfo.InvariantCulture),
            ["enabledSummary"] = EnabledSummary(profile.Enabled),
            ["storeKind"] = declaredStore?.Kind ?? string.Empty,
            ["storeId"] = declaredStore?.AppId.Value ?? string.Empty,
        };
        var canLaunchProfile = RecipeInstallLaunch.CanLaunchProfileCore(
            runtime, pack, status, profile) is not null;
        var activationReady = profile.Active
            || (canActivateGame && RecipeRuntime.CanReadProfile(context, profile.Name));
        var launchable = canLaunchProfile && activationReady;
        if (launchable)
        {
            facts["launch.kind"] = RecipeInstallLaunch.Kind;
            facts["launch.subject"] = RecipeInstallLaunch.ProfileSubject(pack, profile.Name);
            if (!profile.Active)
                facts["launch.select"] = "true";
        }
        return new GameTarget(
            Id,
            DisplayName,
            RecipeContent.CanonicalInstanceId(pack, profile.Name),
            profile.DisplayName,
            GameTargetKind.Profile,
            GameTargetIsolation.Switched,
            pack.Version,
            profile.Packages,
            Active: profile.Active,
            Installed: status.Installed)
        {
            Detail = $"{profile.Enabled} enabled · {profile.Packages} package(s)",
            Facts = facts,
            Capabilities = launchable
                ? RecipeProfileTargetCapabilitiesWithLaunch
                : RecipeProfileTargetCapabilities,
            CheckpointSets = [ContentInstanceIds.Single],
            Rules = new GameTargetRules(
                CanSelect: true,
                CanCreate: true,
                CanDelete: !profile.Active,
                RequiresClosedGame: true,
                AllowsAutoApply: true),
        };
    }

    private GameTarget[] CurrentTargets(
        GamePack pack,
        RecipeContext context,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var status = context.Status;
        var facts = InstanceFacts(pack, status);
        var view = InstanceView(pack, status, facts, art: null);
        return BuildTargets(pack, context, context.Profiles.List(), view, facts);
    }

    private static GameStatus Failure(string id, string displayName, string message) =>
        new(
            id,
            displayName,
            Ready: false,
            "The pack could not be read.",
            [new ReadinessStep("Pack state readable", false, "rl recipe packs validate")],
            "rl recipe packs validate")
        {
            Source = GameCardSources.Recipe,
            Kind = "recipe",
            Facts = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["source"] = GameCardSources.Recipe,
                ["kind"] = "recipe",
                ["error"] = message,
            },
        };
}

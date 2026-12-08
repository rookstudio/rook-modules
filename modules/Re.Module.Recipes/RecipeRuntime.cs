using System.Globalization;
using Re.GameFamilies.Loaders;
using Re.GameFamilies.Thunderstore;
using Re.GameKit;
using Re.Module.Sdk;
using Re.Platform;
using Re.Platform.Local;
using Re.Product;
using Re.Steam;

namespace Re.Module.Recipes;

/// <summary>One pack's local state, read from Steam manifests, the loader manifest and the active
/// profile. It never fetches metadata, never creates a profile and never launches a game.</summary>
internal sealed record RecipePackStatus(
    GamePack Pack,
    bool SteamFound,
    string? SteamRoot,
    SteamApp? App,
    LoaderState Loader,
    ProfileSummary? ActiveProfile,
    int EnabledMods,
    int ProfileCount,
    bool Running,
    string LayoutRoot,
    string? GameDirectory,
    string Next)
{
    public bool Installed => App is { FullyInstalled: true }
        && !string.IsNullOrWhiteSpace(GameDirectory)
        && Directory.Exists(GameDirectory);
}

/// <summary>One resolved direct launch: the program, its arguments, the working directory and the
/// Steam identity variables. It is pure data so a plan can be asserted without starting a
/// process.</summary>
internal sealed record RecipeContext(
    RecipePackStatus Status,
    LoaderLayout Layout,
    LoaderInstaller Loader,
    IContentProfiles Profiles);

/// <summary>One resolved direct launch: the program, its arguments, the working directory and the
/// Steam identity variables. It is pure data so a plan can be asserted without starting a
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

/// <summary>The shared composition for every pack: discovery, loader/profile primitives and the
/// neutral status records. It names no game; every game fact comes from a pack.</summary>
internal sealed class RecipeRuntime
{
    private static readonly TimeSpan SteamDiscoveryLifetime = TimeSpan.FromSeconds(3);

    private readonly ProductPaths _paths;
    private readonly ModuleOptions _options;
    private readonly HttpClient _http;
    private readonly IProcessQuery? _processes;
    private readonly uint[] _appIds;
    private readonly object _steamGate = new();
    private SteamEnvironment? _steam;
    private DateTimeOffset? _steamAt;

    public RecipeRuntime(
        ProductPaths paths,
        ModuleOptions options,
        PackCatalog catalog,
        ThunderstoreCatalog gameCatalog,
        HttpClient http,
        IProcessQuery? processes,
        bool allowEffects)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        Catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        GameCatalog = gameCatalog ?? throw new ArgumentNullException(nameof(gameCatalog));
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _processes = processes;
        AllowEffects = allowEffects;
        _appIds = catalog.Packs
            .Where(pack => pack.Game.Stores.Count > 0)
            .Select(pack => pack.Game.Stores[0].AppId)
            .Distinct()
            .ToArray();
    }

    public PackCatalog Catalog { get; }

    /// <summary>Every Thunderstore game the generated catalog knows, with its pack support.</summary>
    public ThunderstoreCatalog GameCatalog { get; }

    public bool AllowEffects { get; }

    public IReadOnlyList<GamePack> Packs => Catalog.Packs;

    /// <summary>Returns why this pack may not mutate local state, or null when effects are
    /// allowed. Both the embedded index trust and the pack's own effectful-family declaration
    /// are checked so a read-only or mismatched build cannot silently install or delete files.</summary>
    public string? EffectfulRefusal(GamePack pack)
    {
        ArgumentNullException.ThrowIfNull(pack);
        if (!AllowEffects)
        {
            return "Effectful recipes are disabled because the embedded pack index is missing, "
                + "stale or does not match this signed module. Repair or reinstall the recipes "
                + "module; set RL_RECIPE_EFFECTS=0 to opt out explicitly.";
        }
        if (!pack.IsEffectfulSupported)
        {
            return $"Pack '{pack.Id}' is read-only in this runtime: its launch mode is "
                + $"'{pack.Launch.Default}' and the effectful family gate is not satisfied.";
        }
        return null;
    }

    public GamePack? Find(string? id) =>
        string.IsNullOrWhiteSpace(id) ? null : Catalog.Find(id.Trim());

    public SteamDiscoveryOptions SteamOptions() => new(
        Root: DeclaredSetting("RL_STEAM_ROOT") ?? DeclaredSetting("RELIB_STEAM_ROOT"));

    private string? DeclaredSetting(string name) =>
        _options.DeclaredSettings.Contains(name) ? _options.Setting(name) : null;

    /// <summary>One Steam library read shared by every card in a status batch. A short lifetime
    /// keeps a fresh install visible without making two hundred packs scan Steam two hundred
    /// times in one overview.</summary>
    public SteamEnvironment? Discover(GamePack pack)
    {
        ArgumentNullException.ThrowIfNull(pack);
        lock (_steamGate)
        {
            var now = DateTimeOffset.UtcNow;
            if (_steamAt is not { } at || now - at > SteamDiscoveryLifetime)
            {
                _steam = SteamEnvironment.Discover(_appIds, SteamOptions());
                _steamAt = now;
            }
            return _steam;
        }
    }

    public bool IsRunning(GamePack pack)
    {
        if (_processes is null || pack.Game.ProcessNames.Count == 0)
            return false;
        return ProcessProbe.IsRunning(_processes, pack.Game.ProcessNames);
    }

    public string LayoutRoot(GamePack pack) =>
        Path.Combine(_paths.Data, pack.Game.StorageKey);

    /// <summary>A cheap probe for the status projection: Steam already reports the app installed,
    /// or this pack has a launcher layout from a loader/profile. It deliberately does not read
    /// loader files or profiles; the full inspection follows only for packs that pass.</summary>
    public bool HasLocalContent(GamePack pack)
    {
        ArgumentNullException.ThrowIfNull(pack);
        if (Directory.Exists(LayoutRoot(pack)))
            return true;
        return pack.Game.Stores.Count > 0
            && Discover(pack)?.FindApp(pack.Game.Stores[0].AppId) is { FullyInstalled: true };
    }

    public LoaderLayout Layout(GamePack pack, SteamApp? app) => new(
        LayoutRoot(pack),
        string.IsNullOrWhiteSpace(app?.InstallDirectory) ? null : app.InstallDirectory);

    public LoaderInstaller Loader(GamePack pack, LoaderLayout layout)
    {
        ArgumentNullException.ThrowIfNull(pack);
        ArgumentNullException.ThrowIfNull(layout);
        var running = IsRunning(pack);
        var family = LoaderFamilies.Require(pack.Loader.Primitive);
        var wrapper = pack.Loader.RootFolder
            ?? pack.Loader.Package.Name;
        var roots = family.BaseRoots.Concat(pack.Loader.ExtraRoots).ToArray();
        return new LoaderInstaller(
            layout,
            new LoaderOptions(
                pack.DisplayName,
                wrapper,
                pack.Loader.TopLevelFiles,
                pack.Loader.AllowedPaths,
                roots)
            {
                PreloaderRelativePath = family.Preloader,
                IsGameRunning = () => running || IsRunning(pack),
            });
    }

    public IContentProfiles Profiles(
        GamePack pack,
        LoaderLayout layout,
        LoaderInstaller loader)
    {
        ArgumentNullException.ThrowIfNull(pack);
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(loader);
        var family = LoaderFamilies.Require(pack.Loader.Primitive);
        var writer = new DirectProfileWriter(layout);
        if (family.ProfileVariant == "recursive")
        {
            return new ContentProfiles(
                layout,
                new ContentProfileOptions
                {
                    ContentRoot = string.Empty,
                    ContentDirectories = ["Mods", "UserData"],
                },
                writer,
                isGameRunning: () => IsRunning(pack));
        }
        return new ContentProfiles(
            layout,
            loader,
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
        var environment = Discover(pack);
        var app = environment?.FindApp(pack.Game.Stores[0].AppId);
        var layout = Layout(pack, app);
        var loader = Loader(pack, layout);
        var profiles = Profiles(pack, layout, loader);
        var loaderState = loader.Inspect();
        var allProfiles = profiles.List();
        var activeName = profiles.ActiveName;
        var active = activeName is null
            ? null
            : allProfiles.FirstOrDefault(profile => string.Equals(
                profile.Name, activeName, StringComparison.Ordinal));
        var enabled = active?.Enabled ?? 0;
        var running = app is { FullyInstalled: true } && IsRunning(pack);
        var status = new RecipePackStatus(
            pack,
            environment is not null,
            environment?.Root,
            app,
            loaderState,
            active,
            enabled,
            allProfiles.Count,
            running,
            layout.LauncherRoot,
            app?.InstallDirectory,
            Next(pack, environment, app, loaderState, active, allProfiles, enabled));
        return new RecipeContext(status, layout, loader, profiles);
    }

    /// <summary>Builds a direct or direct-script launch without starting anything. The platform
    /// executable is chosen from the pack: an <c>.exe</c> on Windows, an extensionless binary
    /// elsewhere. With the loader installed, a declared script becomes the program and the game
    /// executable its first argument.</summary>
    internal static RecipeLaunchPlan? PlanDirect(
        GamePack pack,
        string? gameDirectory,
        bool loaderInstalled,
        IReadOnlyList<string>? arguments = null)
    {
        ArgumentNullException.ThrowIfNull(pack);
        if (string.IsNullOrWhiteSpace(gameDirectory) || pack.Game.Stores.Count == 0)
            return null;
        var windows = OperatingSystem.IsWindows();
        var executable = pack.Game.Executables.FirstOrDefault(candidate =>
            windows
                ? candidate.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                : !candidate.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));
        if (executable is null)
            return null;

        var extra = arguments ?? [];
        var appId = pack.Game.Stores[0].AppId.ToString(CultureInfo.InvariantCulture);
        var environment = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["SteamAppId"] = appId,
            ["SteamGameId"] = appId,
        };
        var script = loaderInstalled ? pack.Launch.Script : null;
        return string.IsNullOrEmpty(script)
            ? new RecipeLaunchPlan(
                "direct",
                Path.Combine(gameDirectory, executable),
                [.. extra],
                gameDirectory,
                environment)
            : new RecipeLaunchPlan(
                "direct-script",
                Path.Combine(gameDirectory, script),
                [executable, .. extra],
                gameDirectory,
                environment);
    }

    private static string Next(
        GamePack pack,
        SteamEnvironment? environment,
        SteamApp? app,
        LoaderState loader,
        ProfileSummary? active,
        IReadOnlyList<ProfileSummary> profiles,
        int enabled)
    {
        if (environment is null)
            return $"Start Steam, then run: rl recipe status {pack.Id}";
        if (app is not { FullyInstalled: true })
            return $"Install {pack.DisplayName} in Steam, then run: rl recipe status {pack.Id}";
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
            return RecipeInstallResult.Refused($"{pack.DisplayName} is not installed in Steam.");
        if (status.Running)
            return RecipeInstallResult.Refused(
                $"{pack.DisplayName} is running. Close the game before installing the loader.");

        var community = ThunderstoreCommunity.Default(pack.Source.Community);
        using var client = new ThunderstoreClient(community);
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
        return new RecipeInstallResult(
            true,
            false,
            result.AlreadyInstalled
                ? "The loader was already installed."
                : $"Installed the loader ({result.Written} file(s), {result.Removed} removed).",
            result.Warnings,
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
        return new RecipeInstallResult(
            true,
            false,
            $"Removed {result.Deleted} loader file(s).",
            result.Warnings,
            null);
    }

    /// <summary>The package client for one pack. The caller owns disposal.</summary>
    public ThunderstoreClient CreateClient(GamePack pack) =>
        new(ThunderstoreCommunity.Default(pack.Source.Community));

    internal static string LoaderLabel(GamePack pack) =>
        LoaderFamilies.Find(pack.Loader.Primitive)?.Label ?? "loader";

    public HttpClient Http => _http;

    public ProductPaths Paths => _paths;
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
        foreach (var pack in runtime.Packs)
        {
            ct.ThrowIfCancellationRequested();
            // Status is an action list, not a catalogue: a pack with no Steam install and no
            // launcher layout cannot have a next step yet. `rl recipe catalog` still lists it.
            if (runtime.HasLocalContent(pack))
                games.Add(new RecipeGameStatus(runtime, pack));
        }
        await Task.CompletedTask.ConfigureAwait(false);
        return games;
    }
}

/// <summary>One pack's card. It composes the same status read the commands use, so the GUI and
/// terminal cannot disagree about what is installed.</summary>
internal sealed class RecipeGameStatus(RecipeRuntime runtime, GamePack pack) : IGameStatus
{
    public string Id => pack.EcosystemId;

    public string DisplayName => pack.DisplayName;

    public async Task<GameStatus> InspectAsync(CancellationToken ct = default)
    {
        var status = runtime.Inspect(pack, ct);
        var steps = new List<ReadinessStep>
        {
            new("Steam detected", status.SteamFound, null),
            new($"{pack.DisplayName} installed", status.Installed,
                status.Installed ? null : $"rl recipe status {pack.Id}"),
            new($"{RecipeRuntime.LoaderLabel(pack)} installed", status.Loader.Installed,
                status.Loader.Installed
                    ? null
                    : $"rl recipe loader install {pack.Id} --allow-network --allow-write"),
            new("Profile active", status.ActiveProfile is not null,
                status.ActiveProfile is not null
                    ? null
                    : $"rl recipe profiles use {pack.Id} default --yes"),
        };
        var summary = !status.SteamFound
            ? "Steam was not found; this pack is installed and launched through Steam."
            : !status.Installed
                ? $"Steam found; {pack.DisplayName} is not installed"
                : !status.Loader.Installed
                    ? $"{pack.DisplayName} is installed; {RecipeRuntime.LoaderLabel(pack)} is not"
                    : status.ActiveProfile is null
                        ? $"{RecipeRuntime.LoaderLabel(pack)} is installed; no profile is active"
                        : $"Ready; {status.EnabledMods} package(s) enabled in "
                            + $"'{status.ActiveProfile.Name}'"
                            + (status.Running ? " (game running)" : string.Empty);
        var activeName = status.ActiveProfile?.Name ?? "default";
        return new GameStatus(
            Id,
            DisplayName,
            status.Installed && status.Loader.Installed,
            summary,
            steps,
            status.Next)
        {
            Capabilities = new GameCapabilities
            {
                HasMods = true,
                ManagesInstall = false,
                ManagesLaunch = false,
                ExternalStore = "steam",
                ContributesInstances = false,
                UsesAccounts = false,
            },
            InstallState = status.Installed
                ? LauncherGameInstallState.Installed
                : status.App?.InstallState ?? LauncherGameInstallState.NotInstalled,
            InstallDetail = status.App is null
                ? "Steam appmanifest"
                : $"Steam appmanifest {status.App.AppId}",
            InstallEvidence = status.App is null
                ? null
                : new LauncherGameInstallEvidence(
                    "steam-appmanifest",
                    status.App.BuildId,
                    status.App.LastUpdated),
            SelectedSubject = new GameSubjectRef("recipe:profile", activeName, activeName),
            Facts = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["steamAppId"] = pack.Game.Stores[0].AppId.ToString(CultureInfo.InvariantCulture),
                ["profile"] = activeName,
                ["enabledMods"] = status.EnabledMods.ToString(CultureInfo.InvariantCulture),
                ["family"] = pack.Family,
                ["packId"] = pack.Id,
            },
        };
    }
}

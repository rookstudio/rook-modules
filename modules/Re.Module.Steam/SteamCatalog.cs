using System.Globalization;
using Re.Steam;

namespace Re.Module.Steam;

/// <summary>Resolves a user's app id or installed name against the local Steam library. Numeric ids
/// are accepted without a manifest so an uninstalled app can still be installed by id; a name
/// resolves only against manifests Steam actually has.</summary>
internal sealed record SteamResolution(
    uint AppId,
    SteamApp? App,
    string? ErrorCode = null,
    string? Error = null)
{
    public bool Resolved => Error is null;
}

/// <summary>The generic Steam library and launch surface. It reads local state only and hands
/// install, verification and launch to Steam's own client through its browser-protocol deep
/// links. Every member reads the shared <see cref="SteamCatalogSource"/>, so a refresh updates
/// commands, cards and doctor from the same snapshot.</summary>
internal sealed class SteamCatalog
{
    private readonly SteamCatalogSource _source;
    private readonly Dictionary<uint, SteamArtwork?> _artwork = [];
    private readonly Lock _artworkGate = new();

    /// <summary>A frozen catalog seam: callers that already discovered once keep that snapshot and
    /// never re-read the disk. Production surfaces use the live source below.</summary>
    public SteamCatalog(
        SteamEnvironment? environment,
        SteamClient? client,
        SteamDiscoveryReport discovery)
        : this(new SteamCatalogSource(
            new SteamCatalogSnapshot(environment, client, discovery)))
    {
    }

    public SteamCatalog(SteamCatalogSource source)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
    }

    private SteamCatalogSnapshot Current => _source.Current();

    public SteamDiscoveryReport Discovery => Current.Discovery;

    public bool SteamFound => Current.Environment is not null;

    public string? Root => Current.Environment?.Root;

    /// <summary>Whether a Steam executable is available to open the client or hand a launch to.</summary>
    public bool ClientAvailable => Current.Client?.Available == true;

    /// <summary>The Steam-side launch configuration for one app, read without starting Steam.</summary>
    public SteamLaunchConfiguration LaunchConfiguration(uint appId) =>
        LaunchConfiguration(Current.Environment, appId);

    private static SteamLaunchConfiguration LaunchConfiguration(
        SteamEnvironment? environment,
        uint appId) =>
        environment?.LaunchConfiguration(appId)
        ?? new SteamLaunchConfiguration(appId, null, null, null, null, null, null, null)
        {
            Detail = "Steam is not installed.",
        };

    public SteamClientState ClientState =>
        Current.Environment?.ClientState
        ?? SteamClientState.NotRunning("Steam is not installed.");

    /// <summary>The last remembered local login, or an unknown state when Steam is absent.</summary>
    public SteamSessionState Session =>
        Current.Environment?.Session
        ?? SteamSessionState.Unknown("Steam is not installed.");

    /// <summary>The Workshop items Steam records for one app. A missing Steam root is empty.</summary>
    public SteamWorkshopState WorkshopState(uint appId) =>
        Current.Environment?.WorkshopState(appId) ?? SteamWorkshopState.Empty(appId);

    /// <summary>One recorded Workshop item's directory, or null when the content is absent.</summary>
    public string? WorkshopItem(uint appId, ulong itemId) =>
        Current.Environment?.WorkshopItem(appId, itemId);

    /// <summary>Measures one recorded Workshop item. The caller must ask explicitly: this walks
    /// the item directory and is more expensive than a manifest read.</summary>
    public SteamWorkshopIntegrity WorkshopIntegrity(
        uint appId,
        ulong itemId,
        CancellationToken ct) =>
        Current.Environment?.WorkshopIntegrity(appId, itemId, ct)
        ?? new SteamWorkshopIntegrity(
            itemId,
            SteamWorkshopIntegrityState.Unknown,
            null,
            null,
            null,
            "Steam is not installed.");

    /// <summary>Asks the Steam client to download Workshop items and waits for each requested item
    /// to settle. An item already present on disk is not requested again unless <paramref
    /// name="force"/> is set. The caller must require explicit consent: the client command is not
    /// documented, creates no subscription and does not auto-update the result.</summary>
    public async Task<SteamWorkshopDownloadView> DownloadWorkshopAsync(
        uint appId,
        IReadOnlyList<ulong> itemIds,
        bool force,
        bool verify,
        TimeSpan timeout,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(itemIds);
        if (itemIds.Count == 0)
            throw new InvalidOperationException("No Workshop item id was provided.");
        if (timeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(timeout));

        // One snapshot for the whole request: a refresh while the download settles must not swap
        // the environment the verification reads.
        var snapshot = Current;
        var environment = snapshot.Environment;
        var client = snapshot.Client;
        if (environment is null || client is null || !client.Available)
        {
            throw new InvalidOperationException(
                "Steam was not found. Install Steam, then run: rl steam list");
        }

        var wanted = itemIds.Distinct().ToArray();
        var present = force
            ? new HashSet<ulong>()
            : wanted.Where(id => Sample(environment, appId, id) is not null).ToHashSet();
        var request = wanted.Where(id => !present.Contains(id)).ToArray();
        if (request.Length > 0)
        {
            var steam = await client.DownloadWorkshopAsync(appId, request, ct)
                .ConfigureAwait(false);
            if (!steam.Started)
            {
                throw new InvalidOperationException(
                    "Steam did not accept the Workshop download request: "
                    + (string.IsNullOrWhiteSpace(steam.Error) ? steam.Output : steam.Error));
            }

            foreach (var id in request)
            {
                await SteamWorkshopSettle.WaitForStableAsync(
                        () => Sample(environment, appId, id),
                        timeout,
                        $"Steam did not finish downloading Workshop item {id} in time. "
                        + "Check the Steam Downloads page, then run the command again.",
                        ct: ct)
                    .ConfigureAwait(false);
            }
        }

        var state = environment.WorkshopState(appId);
        var items = new List<SteamWorkshopDownloadItemView>(wanted.Length);
        foreach (var id in wanted)
        {
            var downloaded = !present.Contains(id);
            var measured = verify || downloaded
                ? environment.WorkshopIntegrity(appId, id, ct)
                : null;
            items.Add(new SteamWorkshopDownloadItemView(
                id,
                measured?.Path ?? environment.WorkshopItem(appId, id),
                Settled: !downloaded || measured?.Path is not null,
                AlreadyPresent: !downloaded,
                RecordedBytes: measured?.ExpectedBytes ?? state.Find(id)?.Size,
                ActualBytes: measured?.ActualBytes,
                Integrity: measured?.State,
                Detail: measured?.Detail));
        }

        return new SteamWorkshopDownloadView(
            appId,
            Requested: request.Length > 0,
            Verified: verify,
            items);
    }

    private static (int Files, long Bytes, long Ticks)? Sample(
        SteamEnvironment environment,
        uint appId,
        ulong itemId)
    {
        var path = environment.WorkshopItem(appId, itemId);
        if (path is null)
            return null;
        try
        {
            var files = Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories).ToArray();
            if (files.Length == 0 || files.Any(IsTransient))
                return null;
            var bytes = 0L;
            var ticks = 0L;
            foreach (var file in files)
            {
                var info = new FileInfo(file);
                bytes += info.Length;
                ticks = Math.Max(ticks, info.LastWriteTimeUtc.Ticks);
            }
            return (files.Length, bytes, ticks);
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool IsTransient(string file) =>
        Path.GetExtension(file).ToLowerInvariant() is
            ".tmp" or ".part" or ".partial" or ".crdownload";

    public IReadOnlyList<SteamApp> Apps => Current.Apps;

    /// <summary>The installed apps a home-screen card should show: content Steam has on disk,
    /// excluding runtimes and tools. A manifest Steam marks uninstalled or unavailable is not a
    /// home-screen game; numeric status and install still work by app id.</summary>
    public IReadOnlyList<SteamApp> Games => Current.Games;

    /// <summary>Every manifest Steam can see, including tools and uninstalled apps. This is the
    /// diagnostic listing behind <c>--all</c>.</summary>
    public IReadOnlyList<SteamApp> AllApps => Current.Apps;

    /// <summary>Finds one app by id, or null when Steam has no manifest for it.</summary>
    public SteamApp? FindApp(uint appId) => Current.Environment?.FindApp(appId);

    /// <summary>The best locally cached artwork for an app, or null when Steam has none. The
    /// result is cached because a home-screen snapshot inspects many cards and cached artwork does
    /// not change while the client is running.</summary>
    public SteamArtwork? Artwork(uint appId) => Artwork(Current.Environment, appId);

    private SteamArtwork? Artwork(SteamEnvironment? environment, uint appId)
    {
        lock (_artworkGate)
        {
            if (_artwork.TryGetValue(appId, out var cached))
                return cached;
            var artwork = environment?.Artwork(appId);
            _artwork[appId] = artwork;
            return artwork;
        }
    }

    /// <summary>App manifests that could not be read or safely resolved.</summary>
    public IReadOnlyList<SteamManifestIssue> ManifestIssues =>
        Current.Environment?.ManifestIssues ?? [];

    /// <summary>Steam installs runtimes and Proton beside games; the default listing hides the
    /// obvious tools while <c>--all</c> keeps them for diagnostics.</summary>
    internal static bool IsSteamTool(SteamApp app)
    {
        // The display name alone is not evidence: a real game can begin with "Proton". Steam's
        // runtime/tool install directories are the stable signal we can read from a manifest.
        var directory = Path.GetFileName(Path.TrimEndingDirectorySeparator(
            app.InstallDirectory));
        return directory.Equals("Proton - Experimental", StringComparison.OrdinalIgnoreCase)
            || directory.Equals("Proton Hotfix", StringComparison.OrdinalIgnoreCase)
            || IsVersionedProton(directory)
            || directory.StartsWith("SteamLinuxRuntime", StringComparison.OrdinalIgnoreCase)
            || directory.StartsWith("Steamworks", StringComparison.OrdinalIgnoreCase)
            || directory.Equals("SteamVR", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsVersionedProton(string directory)
    {
        var prefix = "Proton ";
        if (!directory.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return false;
        var rest = directory[prefix.Length..];
        return rest.Length > 0 && (char.IsAsciiDigit(rest[0]));
    }

    /// <summary>Resolves one selector: a decimal app id, an exact name, or a unique name
    /// substring.</summary>
    public SteamResolution Resolve(string selector)
    {
        if (string.IsNullOrWhiteSpace(selector))
        {
            return new SteamResolution(
                0, null, "steam.app-required",
                "Give a Steam app id or an installed game name, for example 'rl steam status 105600'.");
        }

        var snapshot = Current;
        var apps = snapshot.Apps;
        var games = snapshot.Games;
        var value = selector.Trim();
        if (uint.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var appId))
            return new SteamResolution(appId, snapshot.Environment?.FindApp(appId));

        // Prefer installed games over tools/uninstalled manifests for a name selector. Numeric ids
        // remain exact, so a diagnostic can still address a tool by id.
        var exact = games
            .Where(app => app.Name.Equals(value, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (exact.Length == 0)
            exact = apps
                .Where(app => app.Name.Equals(value, StringComparison.OrdinalIgnoreCase))
                .ToArray();
        if (exact.Length == 1)
            return new SteamResolution(exact[0].AppId, exact[0]);
        if (exact.Length > 1)
            return Ambiguous(value, exact);

        var matches = games
            .Where(app => app.Name.Contains(value, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (matches.Length == 0)
            matches = apps
                .Where(app => app.Name.Contains(value, StringComparison.OrdinalIgnoreCase))
                .ToArray();
        if (matches.Length == 1)
            return new SteamResolution(matches[0].AppId, matches[0]);
        if (matches.Length > 1)
            return Ambiguous(value, matches);

        return new SteamResolution(
            0, null, "steam.app-not-found",
            $"No installed Steam game matches '{value}'. Run 'rl steam list' or pass the app id.");
    }

    /// <summary>Builds the fact set for one app, including the launch configuration Steam would
    /// apply and the compatibility prefix it would create.</summary>
    public SteamAppStatus Status(uint appId, SteamApp? app)
    {
        var environment = Current.Environment;
        var steamFound = environment is not null;
        var launch = LaunchConfiguration(environment, appId);
        var (prefixExists, prefixVersion) = Prefix(environment, appId);
        var installState = app?.InstallState
            ?? (steamFound ? SteamInstallState.NotInstalled : SteamInstallState.Unavailable);
        var artwork = Artwork(environment, appId);
        return new SteamAppStatus(
            steamFound,
            environment?.Root,
            environment?.ClientState
                ?? SteamClientState.NotRunning("Steam is not installed."),
            environment?.Session
                ?? SteamSessionState.Unknown("Steam is not installed."),
            environment?.Ownership ?? SteamOwnershipState.Unknown,
            appId,
            app?.Name,
            app?.FullyInstalled == true,
            installState,
            app?.InstallDirectory,
            app?.LibraryRoot,
            app?.BuildId,
            app?.LastUpdated,
            launch,
            prefixExists,
            prefixVersion,
            Next(appId, app, installState, launch),
            environment?.ManifestIssues ?? [])
        {
            Artwork = artwork,
            Transfer = app?.Transfer,
            SizeOnDisk = app?.SizeOnDisk,
            TargetBuildId = app?.TargetBuildId,
            InstalledDepots = app?.InstalledDepots ?? [],
            SharedDepots = app?.SharedDepots ?? [],
        };
    }

    public async Task<SteamActionResult> InstallAsync(
        uint appId,
        bool allowLaunch,
        CancellationToken ct)
    {
        var snapshot = Current;
        var environment = snapshot.Environment;
        var client = snapshot.Client;
        var app = environment?.FindApp(appId);
        if (app is not null
            && app.InstallState is SteamInstallState.Installed
                or SteamInstallState.UpdatePending
                or SteamInstallState.Installing
                or SteamInstallState.Queued)
        {
            var state = app.InstallState;
            var next = SteamInstallState.IsLaunchable(state)
                ? $"rl steam play {appId} --allow-launch"
                : $"rl steam status {appId}";
            return new SteamActionResult(
                true, false, true, "install", appId, next, null, null, null)
            {
                InstallState = state,
            };
        }
        if (environment is null || client is null || !client.Available)
        {
            return Refuse(
                "install", appId,
                "Steam was not found. Install Steam, then run: rl steam list",
                "steam.steam-missing");
        }
        if (!allowLaunch)
        {
            return new SteamActionResult(
                false, true, false, "install", appId,
                $"rl steam install {appId} --allow-launch", null, null, null);
        }

        // These are explicit, user-initiated browser-protocol links. Install is used by Valve's
        // own Steamworks documentation; verify is a compatible deep link, not process injection.
        var corrupt = app?.InstallState == SteamInstallState.FilesCorrupt;
        var result = corrupt
            ? await client.ValidateAsync(appId, ct).ConfigureAwait(false)
            : await client.InstallAsync(appId, ct).ConfigureAwait(false);
        return new SteamActionResult(
            result.AwaitingSteam,
            false,
            false,
            corrupt ? "validate" : "install",
            appId,
            result.AwaitingSteam ? $"rl steam status {appId}" : null,
            result.AwaitingSteam ? null : Failure(result),
            null,
            result)
        {
            InstallState = app?.InstallState,
        };
    }

    public async Task<SteamActionResult> PlayAsync(
        uint appId,
        bool allowLaunch,
        IReadOnlyList<string>? arguments,
        CancellationToken ct)
    {
        var snapshot = Current;
        var environment = snapshot.Environment;
        var client = snapshot.Client;
        if (environment is null || client is null || !client.Available)
        {
            return Refuse(
                "play", appId,
                "Steam was not found. Install Steam, then run: rl steam list",
                "steam.steam-missing");
        }

        var app = environment.FindApp(appId);
        var status = Status(appId, app);
        if (app is null || status.InstallState is
            SteamInstallState.NotInstalled or SteamInstallState.Unavailable)
        {
            return Refuse(
                "play", appId,
                $"Steam app {appId} is not installed.",
                "steam.not-installed",
                $"rl steam install {appId} --allow-launch");
        }
        if (status.InstallState == SteamInstallState.FilesCorrupt)
        {
            return Refuse(
                "play", appId,
                $"Steam reports missing or corrupt files for app {appId}. Verify the install in "
                + "Steam, then run 'rl steam status " + appId + "'.",
                "steam.files-corrupt",
                $"rl steam install {appId} --allow-launch");
        }
        if (!SteamInstallState.IsLaunchable(status.InstallState))
        {
            return Refuse(
                "play", appId,
                $"Steam app {appId} is {status.InstallState}; wait for Steam to finish, then run "
                + $"'rl steam status {appId}'.",
                "steam.not-ready",
                $"rl steam status {appId}");
        }
        if (status.Launch.CompatToolInstalled == false)
        {
            var fix = status.Launch.CompatToolIsGlobal
                ? "Install it in Steam, or change Steam's global compatibility default."
                : "Install that compatibility tool in Steam, or remove the per-app mapping.";
            return Refuse(
                "play", appId,
                status.Launch.CompatToolIsGlobal
                    ? $"Steam's global compatibility tool '{status.Launch.CompatTool}' is not "
                        + "installed. " + fix
                    : $"Steam maps app {appId} to '{status.Launch.CompatTool}', which is not "
                        + "installed. " + fix,
                "steam.compat-tool-missing");
        }
        if (!allowLaunch)
        {
            return new SteamActionResult(
                false, true, false, "play", appId,
                $"rl steam play {appId} --allow-launch", null, null, null);
        }

        var result = await client.LaunchAsync(appId, arguments, ct).ConfigureAwait(false);
        var accepted = result.AwaitingSteam;
        return new SteamActionResult(
            accepted,
            false,
            false,
            "play",
            appId,
            null,
            accepted ? null : Failure(result),
            null,
            result)
        {
            LaunchOutcome = accepted
                ? SteamActionOutcome.ExternalHandoff
                : SteamActionOutcome.Refused,
        };
    }

    private static SteamResolution Ambiguous(string value, IReadOnlyList<SteamApp> matches) =>
        new(
            0,
            null,
            "steam.app-ambiguous",
            $"'{value}' matches {matches.Count} installed Steam games: "
            + string.Join(", ", matches.Select(app => $"{app.Name} ({app.AppId})"))
            + ". Pass the app id.");

    private static SteamActionResult Refuse(
        string action,
        uint appId,
        string error,
        string code,
        string? nextCommand = null) =>
        new(false, false, false, action, appId, nextCommand, error, null, null)
        {
            LaunchOutcome = action == "play" ? SteamActionOutcome.Refused : null,
            ErrorCode = code,
        };

    private static string Failure(SteamCommandResult result) =>
        string.IsNullOrWhiteSpace(result.Error) ? result.Output : result.Error;

    private static string Next(
        uint appId,
        SteamApp? app,
        string installState,
        SteamLaunchConfiguration launch)
    {
        if (installState == SteamInstallState.Unavailable)
            return "Install Steam, then run: rl steam list";
        if (app is null)
            return $"rl steam install {appId} --allow-launch";
        if (installState is SteamInstallState.Installing or SteamInstallState.Queued)
            return $"Steam is working on app {appId}; run: rl steam status {appId}";
        if (!SteamInstallState.IsLaunchable(installState))
            return $"rl steam install {appId} --allow-launch";
        return $"rl steam play {appId} --allow-launch";
    }

    private static (bool Exists, string? Version) Prefix(
        SteamEnvironment? environment,
        uint appId)
    {
        if (environment is null)
            return (false, null);
        var id = appId.ToString(CultureInfo.InvariantCulture);
        foreach (var library in environment.Libraries)
        {
            var directory = Path.Combine(library.SteamApps, "compatdata", id);
            if (!Directory.Exists(directory))
                continue;
            var version = Path.Combine(directory, "version");
            if (!File.Exists(version))
                return (true, null);
            try
            {
                var text = File.ReadAllText(version).Trim();
                return (true, text.Length == 0 ? null : text);
            }
            catch (Exception exception) when (exception is
                IOException or UnauthorizedAccessException)
            {
                return (true, null);
            }
        }
        return (false, null);
    }
}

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

/// <summary>The generic Steam library and launch surface. It reads local state only and hands every
/// install, update and launch to Steam's own client.</summary>
internal sealed class SteamCatalog(
    SteamEnvironment? environment,
    SteamClient? client,
    SteamDiscoveryReport discovery)
{
    private readonly IReadOnlyList<SteamApp> _apps = environment is null
        ? []
        : environment.Apps
            .OrderBy(app => app.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(app => app.AppId)
            .ToArray();

    public SteamDiscoveryReport Discovery { get; } = discovery;

    public bool SteamFound => environment is not null;

    public string? Root => environment?.Root;

    public IReadOnlyList<SteamApp> Apps => _apps;

    /// <summary>The installed apps a home-screen card should show: games, not Proton runtimes or
    /// Steamworks tools.</summary>
    public IReadOnlyList<SteamApp> Games =>
        _apps.Where(app => !IsSteamTool(app)).ToArray();

    /// <summary>Finds one app by id, or null when Steam has no manifest for it.</summary>
    public SteamApp? FindApp(uint appId)
    {
        foreach (var app in _apps)
        {
            if (app.AppId == appId)
                return app;
        }

        return null;
    }

    /// <summary>The best locally cached artwork for an app, or null when Steam has none.</summary>
    public SteamArtwork? Artwork(uint appId) => environment?.Artwork(appId);

    /// <summary>App manifests that could not be read or safely resolved.</summary>
    public IReadOnlyList<SteamManifestIssue> ManifestIssues =>
        environment?.ManifestIssues ?? [];

    /// <summary>Steam installs runtimes and Proton beside games; the default listing hides the
    /// obvious tools while <c>--all</c> keeps them for diagnostics.</summary>
    internal static bool IsSteamTool(SteamApp app)
    {
        var name = app.Name;
        return name.StartsWith("Proton", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Steam Linux Runtime", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Steamworks Common", StringComparison.OrdinalIgnoreCase);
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

        var value = selector.Trim();
        if (uint.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var appId))
            return new SteamResolution(appId, environment?.FindApp(appId));

        var exact = _apps
            .Where(app => app.Name.Equals(value, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (exact.Length == 1)
            return new SteamResolution(exact[0].AppId, exact[0]);
        if (exact.Length > 1)
            return Ambiguous(value, exact);

        var matches = _apps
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
        var launch = environment?.LaunchConfiguration(appId)
            ?? new SteamLaunchConfiguration(appId, null, null, null, null, null, null, null)
            {
                Detail = "Steam is not installed.",
            };
        var (prefixExists, prefixVersion) = Prefix(appId);
        var installState = app?.InstallState
            ?? (SteamFound ? SteamInstallState.NotInstalled : SteamInstallState.Unavailable);
        var artwork = environment?.Artwork(appId);
        return new SteamAppStatus(
            SteamFound,
            Root,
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
            Next(appId, app, installState),
            environment?.ManifestIssues ?? [])
        {
            Artwork = artwork,
        };
    }

    public async Task<SteamActionResult> InstallAsync(
        uint appId,
        bool allowLaunch,
        CancellationToken ct)
    {
        var app = environment?.FindApp(appId);
        if (app?.InstallState == SteamInstallState.Installed)
        {
            return new SteamActionResult(
                true, false, true, "install", appId, $"rl steam status {appId}", null, null, null);
        }
        if (environment is null || client is null)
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

        var result = await client.InstallAsync(appId, ct).ConfigureAwait(false);
        return new SteamActionResult(
            result.AwaitingSteam,
            false,
            false,
            "install",
            appId,
            result.AwaitingSteam ? $"rl steam status {appId}" : null,
            result.AwaitingSteam ? null : Failure(result),
            null,
            result);
    }

    public async Task<SteamActionResult> PlayAsync(
        uint appId,
        bool allowLaunch,
        IReadOnlyList<string>? arguments,
        CancellationToken ct)
    {
        if (environment is null || client is null)
        {
            return Refuse(
                "play", appId,
                "Steam was not found. Install Steam, then run: rl steam list",
                "steam.steam-missing");
        }

        var app = environment.FindApp(appId);
        var status = Status(appId, app);
        if (app is null || status.InstallState is
            SteamInstallState.NotInstalled
            or SteamInstallState.Unavailable
            or SteamInstallState.FilesCorrupt)
        {
            return Refuse(
                "play", appId,
                $"Steam app {appId} is not installed.",
                "steam.not-installed",
                $"rl steam install {appId} --allow-launch");
        }
        if (status.Launch.CompatToolInstalled == false)
        {
            return Refuse(
                "play", appId,
                $"Steam maps app {appId} to '{status.Launch.CompatTool}', which is not installed. "
                + "Install that compatibility tool in Steam, or remove the per-app mapping.",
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

    private static string Next(uint appId, SteamApp? app, string installState)
    {
        if (installState == SteamInstallState.Unavailable)
            return "Install Steam, then run: rl steam list";
        if (app is null)
            return $"rl steam install {appId} --allow-launch";
        if (installState is SteamInstallState.Installing or SteamInstallState.Queued)
            return $"Steam is working on app {appId}; run: rl steam status {appId}";
        if (!app.FullyInstalled)
            return $"rl steam install {appId} --allow-launch";
        return $"rl steam play {appId} --allow-launch";
    }

    private (bool Exists, string? Version) Prefix(uint appId)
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

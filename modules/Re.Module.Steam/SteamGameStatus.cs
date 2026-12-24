using System.Globalization;
using Re.Product;
using Re.Steam;
using Re.Vocab.Core;

namespace Re.Module.Steam;

/// <summary>One installed Steam app as a home-screen game. Steam owns install, updates and launch;
/// the card reports that external-store relationship instead of pretending the launcher supervises
/// them. The id is stable across launches: <c>steam:&lt;appid&gt;</c>.</summary>
internal sealed class SteamGameStatus(SteamCatalog catalog, uint appId)
    : IGameStatus, IExternalStoreGame
{
    internal const string IdPrefix = "steam:";

    /// <summary>The subject kind registered for a direct Steam app launch.</summary>
    internal const string LaunchKind = SteamDirectLaunch.Kind;

    private static readonly GameCapabilities DeclaredCapabilities = new()
    {
        ContributesInstances = false,
        UsesAccounts = false,
        HasMods = false,
        ManagesInstall = false,
        // Play hands the launch to Steam; Rook never owns or supervises the game process.
        CanLaunch = true,
        SupervisesProcess = false,
        ExternalStores = ["steam"],
    };

    private static readonly IReadOnlyList<string> Stores = ["steam"];

    /// <inheritdoc />
    public string Id => IdPrefix + appId.ToString(CultureInfo.InvariantCulture);

    /// <inheritdoc />
    public IReadOnlyList<string> ExternalStores => Stores;

    /// <inheritdoc />
    public string DisplayName =>
        catalog.FindApp(appId)?.Name ?? $"Steam app {appId.ToString(CultureInfo.InvariantCulture)}";

    /// <inheritdoc />
    public Task<GameStatus> InspectAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var status = catalog.Status(appId, catalog.FindApp(appId));
        var installed = status.InstallState is
            SteamInstallState.Installed
            or SteamInstallState.UpdatePending
            or SteamInstallState.Installing
            or SteamInstallState.Queued;
        var compatible = status.Launch.CompatToolInstalled != false;
        var steamAvailable = status.SteamFound && catalog.ClientAvailable;
        var ready = steamAvailable
            && SteamInstallState.IsLaunchable(status.InstallState)
            && compatible;
        var steps = new List<ReadinessStep>(3)
        {
            new("Steam available", steamAvailable,
                steamAvailable ? null : "Install Steam, then run: rl steam list"),
            new("Installed", installed,
                installed
                    ? null
                    : $"rl steam install {appId.ToString(CultureInfo.InvariantCulture)} "
                        + "--allow-launch"),
            new("Ready to play", ready,
                ready
                    ? null
                    : $"rl steam status {appId.ToString(CultureInfo.InvariantCulture)}"),
        };

        var art = catalog.Artworks(appId);
        var logo = art.FirstOrDefault(a => a.Kind == SteamArtworkKind.Logo);
        var backdrop = art.FirstOrDefault(a => a.Kind == SteamArtworkKind.Hero);
        var cover = art.FirstOrDefault(a => a.Kind == SteamArtworkKind.Capsule)
            ?? art.FirstOrDefault(a => a.Kind == SteamArtworkKind.Header)
            ?? backdrop
            ?? art.FirstOrDefault(a => a.Kind == SteamArtworkKind.Icon);
        var icon = cover?.Kind == SteamArtworkKind.Icon;
        return Task.FromResult(new GameStatus(
            Id,
            DisplayName,
            ready,
            Summary(catalog, status),
            steps,
            Next(catalog, status, ready))
        {
            Targets =
            [
                new GameTarget(
                    Id,
                    DisplayName,
                    "install",
                    DisplayName,
                    GameTargetKind.Global,
                    GameTargetIsolation.GlobalMutation,
                    Version: null,
                    ContentCount: 0,
                    Active: true,
                    Installed: installed)
                {
                    Detail = Detail(status),
                    Facts = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["launch.kind"] = LaunchKind,
                        ["launch.subject"] = appId.ToString(CultureInfo.InvariantCulture),
                    },
                    Capabilities = [GameTargetCapabilities.Launch],
                    Rules = new GameTargetRules(
                        CanSelect: false,
                        CanCreate: false,
                        CanDelete: false),
                },
            ],
            Capabilities = DeclaredCapabilities,
            OwningStore = "steam",
            Source = GameCardSources.Store,
            Kind = "store",
            ExternalIdentity = new GameExternalIdentity(
                SteamIdentity.AppKind,
                appId.ToString(CultureInfo.InvariantCulture)),
            InstallState = InstallState(status),
            InstallDetail = Detail(status),
            InstallEvidence = new LauncherGameInstallEvidence(
                "steam", status.BuildId, status.UpdatedAt),
            Image = cover is null
                ? null
                : new ImageRef(icon ? ImageRole.Icon : ImageRole.Emblem, cover.Path),
            Branding = logo is null && backdrop is null ? null : new GameBranding
            {
                Logo = logo is null ? null : new(ImageRole.Emblem, logo.Path),
                Backdrop = backdrop is null ? null : new(ImageRole.Generic, backdrop.Path),
            },
        });
    }

    private static string Summary(SteamCatalog catalog, SteamAppStatus status)
    {
        if (!status.SteamFound)
            return "Steam was not found.";
        if (!catalog.ClientAvailable)
            return "The Steam client executable was not found.";
        if (status.AppName is null)
            return "Not installed; Steam owns the install.";
        if (status.InstallState == SteamInstallState.FilesCorrupt)
            return "Steam reports missing or corrupt files.";
        if (status.InstallState is SteamInstallState.Installing or SteamInstallState.Queued)
            return status.Transfer is { IsActive: true } transfer
                ? $"Steam is working on this app ({transfer.Percent}% moved)."
                : "Steam is working on this app.";
        if (status.InstallState == SteamInstallState.UpdatePending)
            return status.Transfer is { IsActive: true } transfer
                ? $"Steam has a pending update ({transfer.Percent}% moved)."
                : "Steam has a pending update.";
        if (status.Launch.CompatToolInstalled == false)
            return status.Launch.CompatToolIsGlobal
                ? $"Steam's global compatibility tool '{status.Launch.CompatTool}' is not installed."
                : $"Mapped compatibility tool '{status.Launch.CompatTool}' is not installed.";
        return status.InstallState == SteamInstallState.Installed
            ? $"Installed{Build(status)}; Steam owns updates."
            : status.InstallState;
    }

    private static string Next(SteamCatalog catalog, SteamAppStatus status, bool ready)
    {
        var app = status.AppId.ToString(CultureInfo.InvariantCulture);
        if (!status.SteamFound || !catalog.ClientAvailable)
            return "Install Steam, then run: rl steam list";
        if (ready)
            return $"rl steam play {app} --allow-launch";
        if (status.InstallState == SteamInstallState.NotInstalled
            || status.InstallState == SteamInstallState.FilesCorrupt
            || status.AppName is null)
            return $"rl steam install {app} --allow-launch";
        return $"rl steam status {app}";
    }

    private static string InstallState(SteamAppStatus status)
    {
        if (!status.SteamFound)
            return LauncherGameInstallState.Unavailable;
        return status.InstallState switch
        {
            SteamInstallState.Installed => LauncherGameInstallState.Installed,
            SteamInstallState.Installing => LauncherGameInstallState.Installing,
            SteamInstallState.Queued => LauncherGameInstallState.Queued,
            SteamInstallState.UpdatePending => LauncherGameInstallState.UpdatePending,
            SteamInstallState.FilesCorrupt => LauncherGameInstallState.FilesCorrupt,
            SteamInstallState.NotInstalled => LauncherGameInstallState.NotInstalled,
            SteamInstallState.Unavailable => LauncherGameInstallState.Unavailable,
            _ => LauncherGameInstallState.Unknown,
        };
    }

    private static string? Detail(SteamAppStatus status)
    {
        if (status.InstallState == SteamInstallState.FilesCorrupt)
            return "Steam reports files corrupt";
        if (status.Transfer is { IsActive: true } transfer)
            return $"{transfer.Percent}% moved";
        if (status.TargetBuildId is { Length: > 0 } target)
            return $"target build {target}";
        if (status.BuildId is { Length: > 0 } build)
            return $"build {build}";
        return status.AppName is null ? null : status.InstallState;
    }

    private static string Build(SteamAppStatus status) =>
        status.BuildId is { Length: > 0 } build ? $" (build {build})" : string.Empty;
}

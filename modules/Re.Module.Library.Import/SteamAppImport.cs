using System.Globalization;
using Re.Module.Sdk;
using Re.Steam;

namespace Re.Module.Library.Import;

/// <summary>Reads installed Steam apps from Steam's own manifests. Steam remains the owner of
/// updates and compatibility; the local recipe only records a launch through the Steam client and
/// copies whichever cached artwork Steam already has.</summary>
internal static class SteamAppImport
{
    internal const string Source = "steam-apps";

    internal static IReadOnlyList<LibraryImportCandidate> Discover(ModuleOptions options)
    {
        var environment = SteamEnvironment.DiscoverAll(
            new SteamDiscoveryOptions(
                Root: options.Setting("RL_STEAM_ROOT")
                    ?? options.Setting("RELIB_STEAM_ROOT"),
                Home: options.Setting("RL_STEAM_HOME")));
        if (environment is null)
        {
            throw new LibraryImportException(
                LocalGameErrors.ImportSourceMissing,
                "Steam was not found. Install Steam or set RL_STEAM_ROOT.");
        }

        var candidates = new List<LibraryImportCandidate>();
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var app in environment.Apps
            .Where(app => app.FullyInstalled && !IsSteamTool(app))
            .OrderBy(app => app.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(app => app.AppId))
        {
            var id = LibraryImportSupport.UniqueId(
                "steam-" + app.AppId.ToString(CultureInfo.InvariantCulture), used);
            var launch = environment.IsFlatpak
                ? $"run com.valvesoftware.Steam -applaunch {app.AppId.ToString(CultureInfo.InvariantCulture)}"
                : $"-applaunch {app.AppId.ToString(CultureInfo.InvariantCulture)}";
            var profile = new LocalLaunchProfile(
                "default",
                "Default",
                environment.Executable,
                LibraryRunner.Native,
                null,
                environment.Root,
                null,
                launch,
                null,
                IsDefault: true,
                RunnerKind: LibraryRunnerKinds.Native);
            var artwork = ArtworkOf(environment, app.AppId);
            var game = new LocalGame(
                id,
                app.Name,
                Metadata: new LocalGameMetadata(
                    Platform: HostPlatform(),
                    Source: Source,
                    SourceId: app.AppId.ToString(CultureInfo.InvariantCulture)),
                Artwork: artwork,
                Profiles: [profile],
                Categories: ["Steam"],
                AddedAt: DateTimeOffset.UtcNow);
            candidates.Add(new LibraryImportCandidate(
                game,
                $"Installed Steam app {app.AppId}; Steam owns updates and compatibility."));
        }

        return candidates;
    }

    private static string HostPlatform() =>
        OperatingSystem.IsWindows()
            ? "Windows"
            : OperatingSystem.IsMacOS()
                ? "macOS"
                : "Linux";

    private static bool IsSteamTool(SteamApp app)
    {
        var directory = Path.GetFileName(Path.TrimEndingDirectorySeparator(
            app.InstallDirectory));
        return directory.Equals("Proton - Experimental", StringComparison.OrdinalIgnoreCase)
            || directory.Equals("Proton Hotfix", StringComparison.OrdinalIgnoreCase)
            || (directory.StartsWith("Proton ", StringComparison.OrdinalIgnoreCase)
                && directory.Length > "Proton ".Length
                && char.IsAsciiDigit(directory["Proton ".Length]))
            || directory.StartsWith("SteamLinuxRuntime", StringComparison.OrdinalIgnoreCase)
            || directory.StartsWith("Steamworks", StringComparison.OrdinalIgnoreCase)
            || directory.Equals("SteamVR", StringComparison.OrdinalIgnoreCase);
    }

    private static LocalGameArtwork ArtworkOf(SteamEnvironment environment, uint appId)
    {
        string? logo = null;
        string? cover = null;
        string? banner = null;
        string? hero = null;
        string? icon = null;
        foreach (var artwork in environment.Artworks(appId))
        {
            switch (artwork.Kind)
            {
                case SteamArtworkKind.Logo when logo is null:
                    logo = artwork.Path;
                    break;
                case SteamArtworkKind.Capsule when cover is null:
                    cover = artwork.Path;
                    break;
                case SteamArtworkKind.Header when banner is null:
                    banner = artwork.Path;
                    break;
                case SteamArtworkKind.Hero when hero is null:
                    hero = artwork.Path;
                    break;
                case SteamArtworkKind.Icon when icon is null:
                    icon = artwork.Path;
                    break;
            }
        }

        return new LocalGameArtwork(logo, cover, banner, hero, icon);
    }
}

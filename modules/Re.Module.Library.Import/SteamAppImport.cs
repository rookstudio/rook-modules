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
            .Where(app => app.FullyInstalled && !app.IsSteamTool())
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

    private static LocalGameArtwork ArtworkOf(SteamEnvironment environment, uint appId)
    {
        var artworks = environment.Artworks(appId);
        // Keep each role separate: the portrait capsule is the recipe cover, the header is the
        // landscape banner, the hero is the scene, the logo is the wordmark and only a real square
        // cache icon fills the square-icon slot. SteamEnvironment already drops placeholders and
        // mismatched shapes, so a tiny icon never masquerades as a cover or backdrop.
        static string? First(IReadOnlyList<SteamArtwork> items, string kind) =>
            items.FirstOrDefault(artwork => artwork.Kind == kind)?.Path;
        return new LocalGameArtwork(
            Logo: First(artworks, SteamArtworkKind.Logo),
            Cover: First(artworks, SteamArtworkKind.Capsule),
            Banner: First(artworks, SteamArtworkKind.Header),
            Hero: First(artworks, SteamArtworkKind.Hero),
            Icon: First(artworks, SteamArtworkKind.Icon));
    }
}

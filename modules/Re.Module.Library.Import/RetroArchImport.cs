using System.Text.Json;
using Re.Module.Sdk;

namespace Re.Module.Library.Import;

/// <summary>Reads RetroArch playlists under the user's config root. Each playlist entry becomes an
/// emulator profile whose file is the ROM and whose runner is RetroArch with the playlist core.</summary>
internal static class RetroArchImport
{
    internal const string Source = "retroarch";

    internal static IReadOnlyList<LibraryImportCandidate> Discover(ModuleOptions options)
    {
        var configRoot = LibraryImportSupport.ExistingDirectory(
            LibraryImportSupport.Setting(options, "RL_RETROARCH_CONFIG")
            ?? Path.Combine(LibraryImportSupport.Xdg("XDG_CONFIG_HOME", ".config"), "retroarch"));
        if (configRoot is null)
        {
            throw new LibraryImportException(
                LocalGameErrors.ImportSourceMissing,
                "RetroArch config was not found. Install RetroArch or set RL_RETROARCH_CONFIG.");
        }

        var playlists = Path.Combine(configRoot, "playlists");
        if (!Directory.Exists(playlists))
            return [];
        var candidates = new List<LibraryImportCandidate>();
        var used = new HashSet<string>(StringComparer.Ordinal);
        LibraryImportSupport.ScanFiles(
            () => Directory.EnumerateFiles(playlists, "*.lpl")
                .OrderBy(path => path, StringComparer.Ordinal),
            candidates,
            file =>
            {
                var playlist = Path.GetFileNameWithoutExtension(file);
                ReadPlaylist(configRoot, playlist, file, used, candidates);
            },
            exception => LibraryImportSupport.Unreadable(
                "retroarch-playlists-unreadable",
                "RetroArch playlists",
                $"Could not read {playlists}: {exception.Message}"),
            (file, exception) =>
            {
                var playlist = Path.GetFileNameWithoutExtension(file);
                return LibraryImportSupport.Unreadable(
                    "retroarch-unreadable-" + LibraryImportSupport.Slug(playlist),
                    "RetroArch " + playlist,
                    $"Could not read {file}: {exception.Message}");
            });

        return candidates;
    }

    private static void ReadPlaylist(
        string configRoot,
        string playlist,
        string file,
        HashSet<string> used,
        List<LibraryImportCandidate> candidates)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(file));
        if (document.RootElement.ValueKind != JsonValueKind.Array)
            return;
        var index = 0;
        foreach (var item in document.RootElement.EnumerateArray())
        {
            index++;
            if (item.ValueKind != JsonValueKind.Object)
                continue;
            var playlistDirectory = Path.GetDirectoryName(file) ?? configRoot;
            var rom = LibraryImportSupport.Json.String(item, "path");
            var label = LibraryImportSupport.Json.String(item, "label")
                ?? LibraryImportSupport.Json.String(item, "name")
                ?? Path.GetFileNameWithoutExtension(rom);
            if (string.IsNullOrWhiteSpace(rom) || string.IsNullOrWhiteSpace(label))
                continue;
            var fullRom = LibraryImportSupport.ExistingFile(
                LibraryImportSupport.ResolveRelative(playlistDirectory, rom));
            if (fullRom is null)
            {
                candidates.Add(new LibraryImportCandidate(
                    new LocalGame(
                        "retroarch-" + LibraryImportSupport.Slug(playlist)
                        + "-" + index,
                        label,
                        Profiles: []),
                    $"ROM not found: {rom}"));
                continue;
            }

            var core = LibraryImportSupport.ExistingFile(
                LibraryImportSupport.ResolveRelative(
                    playlistDirectory,
                    LibraryImportSupport.Json.String(item, "core_path")));
            var runnerArguments = core is null
                ? null
                : "-L " + LibraryText.Quote(core);
            var id = LibraryImportSupport.UniqueId(
                "retroarch-" + LibraryImportSupport.Slug(playlist)
                + "-" + LibraryImportSupport.Slug(label),
                used);
            var profile = new LocalLaunchProfile(
                "default",
                "Default",
                fullRom,
                "retroarch",
                runnerArguments,
                Path.GetDirectoryName(fullRom),
                null,
                null,
                null,
                IsDefault: true,
                RunnerKind: LibraryRunnerKinds.Emulator);
            var artwork = Artwork(configRoot, playlist, label);
            var game = new LocalGame(
                id,
                label,
                Metadata: new LocalGameMetadata(
                    Platform: playlist,
                    Source: Source,
                    SourceId: playlist + "/" + label),
                Artwork: artwork,
                Profiles: [profile],
                Categories: ["RetroArch"],
                AddedAt: DateTimeOffset.UtcNow);
            candidates.Add(new LibraryImportCandidate(
                game,
                core is null
                    ? $"RetroArch playlist {playlist}; no core path was recorded."
                    : $"RetroArch playlist {playlist}; core {Path.GetFileName(core)}."));
        }
    }

    private static LocalGameArtwork Artwork(string configRoot, string playlist, string label)
    {
        var thumbnails = Path.Combine(configRoot, "thumbnails", playlist);
        return new LocalGameArtwork(
            Logo: Find(thumbnails, "Named_Logos", label),
            Cover: Find(thumbnails, "Named_Boxarts", label),
            Banner: Find(thumbnails, "Named_Titles", label),
            Hero: Find(thumbnails, "Named_Snaps", label));
    }

    private static string? Find(string directory, string role, string label)
    {
        foreach (var extension in new[] { ".png", ".jpg", ".jpeg" })
        {
            var path = Path.Combine(directory, role, label + extension);
            if (File.Exists(path))
                return path;
        }

        return null;
    }
}

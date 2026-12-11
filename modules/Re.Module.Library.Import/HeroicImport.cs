using System.Text.Json;
using Re.Module.Sdk;

namespace Re.Module.Library.Import;

/// <summary>Reads Heroic's cached store libraries without starting Heroic or any store client.
/// Only entries Heroic marks installed are copied; paths and artwork are read from the same files
/// Heroic uses for its own library.</summary>
internal static class HeroicImport
{
    internal const string Source = "heroic";

    private static readonly (string File, string Label)[] Stores =
    [
        ("legendary_library.json", "Epic"),
        ("gog_library.json", "GOG"),
        ("nile_library.json", "Amazon"),
        ("zoom_library.json", "Ubisoft"),
        ("sideload_apps/library.json", "Sideload"),
    ];

    internal static IReadOnlyList<LibraryImportCandidate> Discover(ModuleOptions options)
    {
        var configured = LibraryImportSupport.Setting(options, "RL_HEROIC_CONFIG");
        var configRoot = ConfiguredRoot(configured);
        if (configRoot is null)
        {
            throw new LibraryImportException(
                LocalGameErrors.ImportSourceMissing,
                configured is null
                    ? "Heroic was not found. Install Heroic or set RL_HEROIC_CONFIG."
                    : $"Heroic config not found at {configured}.");
        }

        var candidates = new List<LibraryImportCandidate>();
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (file, label) in Stores)
        {
            var path = FindStoreFile(configRoot, file);
            if (path is null)
                continue;
            try
            {
                ReadStore(path, label, configRoot, used, candidates);
            }
            catch (Exception exception) when (exception is
                IOException or UnauthorizedAccessException or JsonException)
            {
                candidates.Add(new LibraryImportCandidate(
                    new LocalGame(
                        $"heroic-{LibraryImportSupport.Slug(label)}-unreadable",
                        $"Heroic {label} library",
                        Profiles: []),
                    $"Could not read {path}: {exception.Message}"));
            }
        }

        return candidates;
    }

    private static string? ConfiguredRoot(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured))
            return LibraryImportSupport.ExistingDirectory(configured);
        var candidates = new[]
        {
            LibraryImportSupport.Xdg("XDG_CONFIG_HOME", ".config") + "/heroic",
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".var/app/com.heroicgameslauncher.hgl/config/heroic"),
        };
        return candidates.Select(LibraryImportSupport.ExistingDirectory)
            .FirstOrDefault(path => path is not null);
    }

    private static string? FindStoreFile(string configRoot, string file)
    {
        foreach (var candidate in new[]
        {
            Path.Combine(configRoot, "store_cache", file),
            Path.Combine(configRoot, file),
        })
        {
            if (File.Exists(candidate))
                return candidate;
        }

        return null;
    }

    private static void ReadStore(
        string path,
        string label,
        string configRoot,
        HashSet<string> used,
        List<LibraryImportCandidate> candidates)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        foreach (var entry in Entries(document.RootElement))
        {
            var appName = Text(entry, "app_name", "appName", "id");
            var title = Text(entry, "title", "name") ?? appName;
            if (string.IsNullOrWhiteSpace(title))
                continue;

            var install = Object(entry, "install");
            var installPath = Text(install, "install_path", "installPath")
                ?? Text(entry, "install_path", "installPath");
            var executable = Text(install, "executable")
                ?? Text(entry, "executable", "exe", "path");
            var installed = Bool(entry, "is_installed", "isInstalled");
            if (installed == false)
                continue;

            var config = ReadGameConfig(configRoot, appName);
            var winePrefix = config.WinePrefix
                ?? Text(entry, "winePrefix", "wine_prefix");
            var resolved = ResolveExecutable(installPath, executable, winePrefix);
            if (resolved is null)
            {
                candidates.Add(Skipped(
                    appName ?? title,
                    $"{title}: Heroic has no installed executable."));
                continue;
            }

            var kind = config.WineBinary is not null
                || config.WineVersion is not null
                || resolved.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                ? LibraryRunnerKinds.Wine
                : LibraryRunnerKinds.Native;
            var runner = kind == LibraryRunnerKinds.Wine
                ? LibraryImportSupport.ExistingFile(config.WineBinary) ?? "wine"
                : LibraryRunner.Native;
            var arguments = Text(install, "launch_parameters", "launchParameters")
                ?? Text(entry, "launch_parameters", "arguments", "args");
            var id = LibraryImportSupport.UniqueId(
                "heroic-" + LibraryImportSupport.Slug(label)
                + "-" + LibraryImportSupport.Slug(appName ?? title),
                used);
            var profile = new LocalLaunchProfile(
                "default",
                "Default",
                resolved,
                runner,
                null,
                LibraryImportSupport.DirectoryPath(installPath),
                LibraryImportSupport.DirectoryPath(winePrefix),
                string.IsNullOrWhiteSpace(arguments) ? null : arguments.Trim(),
                null,
                IsDefault: true,
                RunnerKind: kind,
                WineArch: kind == LibraryRunnerKinds.Wine ? "win64" : null);
            var artwork = new LocalGameArtwork(
                Logo: LocalImage(Text(entry, "art_logo", "artLogo")),
                Cover: LocalImage(Text(entry, "art_cover", "artCover")),
                Banner: LocalImage(Text(entry, "art_background", "artBackground")),
                Hero: LocalImage(Text(entry, "art_hero", "artHero")),
                Icon: LocalImage(Text(entry, "art_square", "artSquare")));
            var game = new LocalGame(
                id,
                title,
                Metadata: new LocalGameMetadata(
                    Developer: Text(entry, "developer"),
                    Publisher: Text(entry, "publisher"),
                    Platform: kind == LibraryRunnerKinds.Wine ? "Windows" : "Linux",
                    Description: Text(entry, "description"),
                    Source: Source,
                    SourceId: appName),
                Artwork: artwork,
                Profiles: [profile],
                Categories: [label],
                AddedAt: DateTimeOffset.UtcNow);
            candidates.Add(new LibraryImportCandidate(
                game,
                $"Heroic {label} entry; installed path and launch settings copied."));
        }
    }

    private static HeroicGameConfig ReadGameConfig(string configRoot, string? appName)
    {
        if (string.IsNullOrWhiteSpace(appName))
            return new HeroicGameConfig();
        foreach (var directory in new[] { "GamesConfig", "gamesconfig" })
        {
            foreach (var extension in new[] { ".json", ".JSON" })
            {
                var path = Path.Combine(configRoot, directory, appName + extension);
                if (!File.Exists(path))
                    continue;
                try
                {
                    using var document = JsonDocument.Parse(File.ReadAllText(path));
                    var root = document.RootElement;
                    var wineVersion = Object(root, "wineVersion");
                    return new HeroicGameConfig(
                        Text(root, "winePrefix", "wine_prefix"),
                        Text(wineVersion, "name") ?? Text(root, "wineVersion"),
                        Text(wineVersion, "bin") ?? Text(root, "wineBinary"));
                }
                catch (Exception exception) when (exception is
                    IOException or UnauthorizedAccessException or JsonException)
                {
                    return new HeroicGameConfig();
                }
            }
        }

        return new HeroicGameConfig();
    }

    private static string? ResolveExecutable(
        string? installPath,
        string? executable,
        string? winePrefix)
    {
        if (string.IsNullOrWhiteSpace(executable))
            return null;
        var value = executable.Trim();
        if (Path.IsPathRooted(value))
        {
            if (value.Contains(':') || value.StartsWith('\\'))
            {
                var mapped = LibraryImportSupport.MapWindowsPath(winePrefix, value);
                return mapped is null ? null : LibraryImportSupport.ExistingFile(mapped);
            }

            return LibraryImportSupport.ExistingFile(value);
        }

        var directory = LibraryImportSupport.ExistingDirectory(installPath);
        return directory is null
            ? null
            : LibraryImportSupport.ExistingFile(Path.Combine(directory, value));
    }

    private static string? LocalImage(string? value) =>
        LibraryImportSupport.ExistingFile(value);

    private static IEnumerable<JsonElement> Entries(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Array)
            return root.EnumerateArray().ToArray();
        if (root.ValueKind != JsonValueKind.Object)
            return [];
        foreach (var name in new[] { "library", "games", "apps" })
        {
            if (TryProperty(root, out var value, name) && value.ValueKind == JsonValueKind.Array)
                return value.EnumerateArray().ToArray();
        }

        // Sideload and some store caches use a store-specific object property rather than the
        // common library array. Any direct array is still a list of games.
        foreach (var property in root.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.Array)
                return property.Value.EnumerateArray().ToArray();
        }

        return [];
    }

    private static LibraryImportCandidate Skipped(string name, string detail) =>
        new(
            new LocalGame(
                "heroic-" + LibraryImportSupport.Slug(name),
                string.IsNullOrWhiteSpace(name) ? "Heroic entry" : name,
                Profiles: []),
            detail);

    private static JsonElement? Object(JsonElement? parent, params string[] names)
    {
        if (parent is not { ValueKind: JsonValueKind.Object } value)
            return null;
        foreach (var name in names)
        {
            if (TryProperty(value, out var child, name) && child.ValueKind == JsonValueKind.Object)
                return child;
        }

        return null;
    }

    private static string? Text(JsonElement? parent, params string[] names)
    {
        if (parent is not { ValueKind: JsonValueKind.Object } value)
            return null;
        foreach (var name in names)
        {
            if (!TryProperty(value, out var child, name))
                continue;
            return child.ValueKind switch
            {
                JsonValueKind.String => child.GetString(),
                JsonValueKind.Number => child.GetRawText(),
                _ => null,
            };
        }

        return null;
    }

    private static bool? Bool(JsonElement? parent, params string[] names)
    {
        if (parent is not { ValueKind: JsonValueKind.Object } value)
            return null;
        foreach (var name in names)
        {
            if (!TryProperty(value, out var child, name))
                continue;
            return child.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.Number => child.GetInt32() != 0,
                JsonValueKind.String when bool.TryParse(child.GetString(), out var parsed) => parsed,
                _ => null,
            };
        }

        return null;
    }

    private static bool TryProperty(JsonElement element, out JsonElement value, string name)
    {
        if (element.TryGetProperty(name, out value))
            return true;
        foreach (var property in element.EnumerateObject())
        {
            if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private sealed record HeroicGameConfig(
        string? WinePrefix = null,
        string? WineVersion = null,
        string? WineBinary = null);
}

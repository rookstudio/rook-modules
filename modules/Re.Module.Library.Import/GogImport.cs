using System.Globalization;
using System.Text.Json;
using Re.Module.Sdk;

namespace Re.Module.Library.Import;

/// <summary>Scans GOG install manifests (<c>goggame-*.info</c>) under the usual Linux install
/// roots. A GOG manifest is a local fact; the importer never asks GOG Galaxy or the store for
/// anything and never touches game files.</summary>
internal static class GogImport
{
    internal const string Source = "gog";

    internal static IReadOnlyList<LibraryImportCandidate> Discover(ModuleOptions options)
    {
        var configured = LibraryImportSupport.Setting(options, "RL_GOG_ROOT");
        var roots = configured is not null
            ? [LibraryImportSupport.ExistingDirectory(configured)]
            : DefaultRoots();
        var existing = roots.Where(root => root is not null).Cast<string>().Distinct().ToArray();
        if (existing.Length == 0)
        {
            throw new LibraryImportException(
                LocalGameErrors.ImportSourceMissing,
                configured is null
                    ? "No GOG install root was found. Set RL_GOG_ROOT or install a GOG game."
                    : $"GOG root not found at {configured}.");
        }

        var candidates = new List<LibraryImportCandidate>();
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var root in existing)
        {
            string[] files;
            try
            {
                files = Directory.EnumerateFiles(root, "goggame-*.info", SearchOption.AllDirectories)
                    .OrderBy(path => path, StringComparer.Ordinal)
                    .ToArray();
            }
            catch (Exception exception) when (exception is
                IOException or UnauthorizedAccessException)
            {
                candidates.Add(new LibraryImportCandidate(
                    new LocalGame(
                        "gog-unreadable-" + LibraryImportSupport.Slug(root),
                        "GOG installs",
                        Profiles: []),
                    $"Could not scan {root}: {exception.Message}"));
                continue;
            }

            foreach (var file in files)
            {
                try
                {
                    var candidate = Read(file, used);
                    if (candidate is not null)
                        candidates.Add(candidate);
                }
                catch (Exception exception) when (exception is
                    IOException or UnauthorizedAccessException or JsonException)
                {
                    candidates.Add(new LibraryImportCandidate(
                        new LocalGame(
                            "gog-unreadable-" + LibraryImportSupport.Slug(Path.GetFileName(file)),
                            "GOG game",
                            Profiles: []),
                        $"Could not read {file}: {exception.Message}"));
                }
            }
        }

        return candidates;
    }

    private static IReadOnlyList<string?> DefaultRoots()
    {
        var roots = new List<string?>
        {
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "GOG Games"),
            Path.Combine(LibraryPaths.DataHome, "GOG"),
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Games", "GOG"),
        };
        if (OperatingSystem.IsWindows())
        {
            foreach (var programFiles in new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            })
            {
                if (!string.IsNullOrWhiteSpace(programFiles))
                {
                    roots.Add(Path.Combine(
                        programFiles, "GOG Galaxy", "Games"));
                }
            }
        }
        return roots;
    }

    private static LibraryImportCandidate? Read(string file, HashSet<string> used)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(file));
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            return null;
        var installDirectory = Path.GetDirectoryName(file) ?? Path.GetTempPath();
        var gameId = Text(root, "gameId", "rootGameID", "productId");
        if (string.IsNullOrWhiteSpace(gameId))
            gameId = Path.GetFileNameWithoutExtension(file).Replace("goggame-", "", StringComparison.Ordinal);
        var name = Text(root, "name", "title") ?? ("GOG " + gameId);
        var profiles = new List<LocalLaunchProfile>();
        var usedProfiles = new HashSet<string>(StringComparer.Ordinal);

        var tasks = Property(root, "playTasks");
        if (tasks is { ValueKind: JsonValueKind.Array } taskArray)
        {
            var index = 0;
            foreach (var task in taskArray.EnumerateArray())
            {
                index++;
                if (task.ValueKind != JsonValueKind.Object
                    || Text(task, "type") is { } type
                    && !type.Equals("FileTask", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var executable = Text(task, "path", "executable");
                var resolved = LibraryImportSupport.ResolveRelative(installDirectory, executable);
                if (resolved is null || !File.Exists(resolved))
                    continue;
                var profileId = index == 1 ? "default" : $"task-{index}";
                var profileName = Text(task, "name") ?? $"Launch {index}";
                profiles.Add(Profile(
                    profileId, profileName, resolved, Text(task, "arguments", "args"),
                    installDirectory, Text(task, "workingDir", "working_dir")));
            }
        }

        if (profiles.Count == 0)
        {
            var command = Object(root, "launchCommand");
            var executable = Text(command, "command", "path")
                ?? Text(root, "launchCommand");
            var resolved = LibraryImportSupport.ResolveRelative(installDirectory, executable);
            if (resolved is not null && File.Exists(resolved))
            {
                profiles.Add(Profile(
                    "default", "Default", resolved,
                    Text(command, "arguments", "args"), installDirectory,
                    Text(command, "workingDir", "working_dir")));
            }
        }

        if (profiles.Count == 0)
            return null;

        var artwork = Artwork(installDirectory);
        var platform = profiles.Any(profile =>
            profile.Executable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            ? "Windows"
            : "Linux";
        var id = LibraryImportSupport.UniqueId(
            "gog-" + LibraryImportSupport.Slug(gameId), used);
        var game = new LocalGame(
            id,
            name,
            Metadata: new LocalGameMetadata(
                Developer: Text(root, "developer"),
                Publisher: Text(root, "publisher"),
                Platform: platform,
                Description: Text(root, "description"),
                Genres: Genres(root),
                Source: Source,
                SourceId: gameId),
            Artwork: artwork,
            Profiles: profiles,
            Categories: ["GOG"],
            AddedAt: DateTimeOffset.UtcNow);
        return new LibraryImportCandidate(
            game,
            $"GOG manifest {gameId}; {profiles.Count} launch profile(s).");
    }

    private static LocalLaunchProfile Profile(
        string id,
        string name,
        string executable,
        string? arguments,
        string installDirectory,
        string? workingDirectory)
    {
        var windowsTarget = executable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
        var wine = windowsTarget && !OperatingSystem.IsWindows();
        return new LocalLaunchProfile(
            id,
            name,
            executable,
            wine ? "wine" : LibraryRunner.Native,
            null,
            LibraryImportSupport.DirectoryPath(workingDirectory) ?? installDirectory,
            null,
            string.IsNullOrWhiteSpace(arguments) ? null : arguments.Trim(),
            null,
            IsDefault: id == "default",
            RunnerKind: wine ? LibraryRunnerKinds.Wine : LibraryRunnerKinds.Native,
            WineArch: wine ? "win64" : null);
    }

    private static LocalGameArtwork Artwork(string directory)
    {
        string? Find(string role) => LibraryImportSupport.FindNamedFile(
            directory, role, ".jpg", ".png", ".jpeg", ".webp");
        return new LocalGameArtwork(
            Logo: Find("logo"),
            Cover: Find("cover"),
            Banner: Find("banner"),
            Hero: Find("hero"),
            Icon: Find("icon"));
    }

    private static IReadOnlyList<string>? Genres(JsonElement root)
    {
        var genres = Property(root, "genres");
        if (genres is not { ValueKind: JsonValueKind.Array } array)
            return null;
        var values = array.EnumerateArray()
            .Select(item => item.ValueKind == JsonValueKind.String ? item.GetString() : null)
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .Cast<string>()
            .ToArray();
        return values.Length == 0 ? null : values;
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

    private static JsonElement? Property(JsonElement? parent, params string[] names)
    {
        if (parent is not { ValueKind: JsonValueKind.Object } value)
            return null;
        foreach (var name in names)
        {
            if (TryProperty(value, out var child, name))
                return child;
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
}

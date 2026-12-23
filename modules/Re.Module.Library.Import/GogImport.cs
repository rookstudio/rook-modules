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
        var existing = LibraryImportSupport.RequiredRoots(
            configured,
            () => DefaultRoots(),
            "No GOG install root was found. Set RL_GOG_ROOT or install a GOG game.",
            value => $"GOG root not found at {value}.");
        var candidates = new List<LibraryImportCandidate>();
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var root in existing)
        {
            LibraryImportSupport.ScanFiles(
                () => Directory
                    .EnumerateFiles(root, "goggame-*.info", SearchOption.AllDirectories)
                    .OrderBy(path => path, StringComparer.Ordinal),
                candidates,
                file =>
                {
                    var candidate = Read(file, used);
                    if (candidate is not null)
                        candidates.Add(candidate);
                },
                exception => LibraryImportSupport.Unreadable(
                    "gog-unreadable-" + LibraryImportSupport.Slug(root),
                    "GOG installs",
                    $"Could not scan {root}: {exception.Message}"),
                (file, exception) => LibraryImportSupport.Unreadable(
                    "gog-unreadable-" + LibraryImportSupport.Slug(Path.GetFileName(file)),
                    "GOG game",
                    $"Could not read {file}: {exception.Message}"));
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
        var gameId = LibraryImportSupport.Json.Text(root, "gameId", "rootGameID", "productId");
        if (string.IsNullOrWhiteSpace(gameId))
            gameId = Path.GetFileNameWithoutExtension(file).Replace("goggame-", "", StringComparison.Ordinal);
        var name = LibraryImportSupport.Json.Text(root, "name", "title") ?? ("GOG " + gameId);
        var profiles = new List<LocalLaunchProfile>();
        var usedProfiles = new HashSet<string>(StringComparer.Ordinal);

        var tasks = LibraryImportSupport.Json.Property(root, "playTasks");
        if (tasks is { ValueKind: JsonValueKind.Array } taskArray)
        {
            var index = 0;
            foreach (var task in taskArray.EnumerateArray())
            {
                index++;
                if (task.ValueKind != JsonValueKind.Object
                    || LibraryImportSupport.Json.Text(task, "type") is { } type
                    && !type.Equals("FileTask", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var executable = LibraryImportSupport.Json.Text(task, "path", "executable");
                var resolved = LibraryImportSupport.ResolveRelative(installDirectory, executable);
                if (resolved is null || !File.Exists(resolved))
                    continue;
                var profileId = index == 1 ? "default" : $"task-{index}";
                var profileName =
                    LibraryImportSupport.Json.Text(task, "name") ?? $"Launch {index}";
                profiles.Add(Profile(
                    profileId, profileName, resolved,
                    LibraryImportSupport.Json.Text(task, "arguments", "args"),
                    installDirectory,
                    LibraryImportSupport.Json.Text(task, "workingDir", "working_dir")));
            }
        }

        if (profiles.Count == 0)
        {
            var command = LibraryImportSupport.Json.Object(root, "launchCommand");
            var executable = LibraryImportSupport.Json.Text(command, "command", "path")
                ?? LibraryImportSupport.Json.Text(root, "launchCommand");
            var resolved = LibraryImportSupport.ResolveRelative(installDirectory, executable);
            if (resolved is not null && File.Exists(resolved))
            {
                profiles.Add(Profile(
                    "default", "Default", resolved,
                    LibraryImportSupport.Json.Text(command, "arguments", "args"),
                    installDirectory,
                    LibraryImportSupport.Json.Text(command, "workingDir", "working_dir")));
            }
        }

        if (profiles.Count == 0)
            return null;

        var artwork = LibraryImportSupport.Artwork(installDirectory);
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
                Developer: LibraryImportSupport.Json.Text(root, "developer"),
                Publisher: LibraryImportSupport.Json.Text(root, "publisher"),
                Platform: platform,
                Description: LibraryImportSupport.Json.Text(root, "description"),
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

    private static IReadOnlyList<string>? Genres(JsonElement root)
    {
        var genres = LibraryImportSupport.Json.Property(root, "genres");
        if (genres is not { ValueKind: JsonValueKind.Array } array)
            return null;
        var values = array.EnumerateArray()
            .Select(item => item.ValueKind == JsonValueKind.String ? item.GetString() : null)
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .Cast<string>()
            .ToArray();
        return values.Length == 0 ? null : values;
    }
}

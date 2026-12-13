using System.Text.Json;
using Re.Module.Sdk;

namespace Re.Module.Library.Import;

/// <summary>Reads installed Epic Games manifests (<c>*.item</c>) from the launcher's own data
/// directory. The importer never starts Epic, never talks to the store and never claims game
/// files; it records the executable and working directory the manifest already names.</summary>
internal static class EpicImport
{
    internal const string Source = "epic";

    internal static IReadOnlyList<LibraryImportCandidate> Discover(ModuleOptions options)
    {
        var configured = LibraryImportSupport.Setting(options, "RL_EPIC_MANIFESTS");
        var roots = configured is not null
            ? [LibraryImportSupport.ExistingDirectory(configured)]
            : DefaultRoots();
        var existing = roots
            .Where(root => root is not null)
            .Cast<string>()
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (existing.Length == 0)
        {
            throw new LibraryImportException(
                LocalGameErrors.ImportSourceMissing,
                configured is null
                    ? "No Epic Games manifest directory was found. Set RL_EPIC_MANIFESTS or install Epic."
                    : $"Epic manifest directory not found at {configured}.");
        }

        var candidates = new List<LibraryImportCandidate>();
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var root in existing)
        {
            string[] files;
            try
            {
                files = Directory
                    .EnumerateFiles(root, "*.item", SearchOption.TopDirectoryOnly)
                    .OrderBy(path => path, StringComparer.Ordinal)
                    .ToArray();
            }
            catch (Exception exception) when (exception is
                IOException or UnauthorizedAccessException)
            {
                candidates.Add(new LibraryImportCandidate(
                    new LocalGame(
                        "epic-unreadable-" + LibraryImportSupport.Slug(root),
                        "Epic installs",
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
                            "epic-unreadable-" + LibraryImportSupport.Slug(Path.GetFileName(file)),
                            "Epic game",
                            Profiles: []),
                        $"Could not read {file}: {exception.Message}"));
                }
            }
        }

        return candidates;
    }

    private static IReadOnlyList<string?> DefaultRoots()
    {
        var roots = new List<string?>();
        if (OperatingSystem.IsWindows())
        {
            var programData = Environment.GetFolderPath(
                Environment.SpecialFolder.CommonApplicationData);
            if (!string.IsNullOrWhiteSpace(programData))
            {
                roots.Add(Path.Combine(
                    programData, "Epic", "EpicGamesLauncher", "Data", "Manifests"));
            }
        }
        else if (OperatingSystem.IsMacOS())
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(home))
            {
                roots.Add(Path.Combine(
                    home, "Library", "Application Support", "Epic",
                    "EpicGamesLauncher", "Data", "Manifests"));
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
        if (Bool(root, "IsIncompleteInstall") || Bool(root, "bIsIncompleteInstall"))
            return null;

        var installDirectory = Text(root, "InstallLocation");
        if (string.IsNullOrWhiteSpace(installDirectory)
            || !Directory.Exists(installDirectory))
        {
            return null;
        }

        var executable = ResolveExecutable(installDirectory, Text(root, "LaunchExecutable"));
        if (executable is null)
            return null;

        var appName = LibraryImportSupport.FirstText(
            Text(root, "AppName"), Text(root, "CatalogItemId"), Text(root, "AppId"))
            ?? Path.GetFileNameWithoutExtension(file);
        var name = LibraryImportSupport.FirstText(
            Text(root, "DisplayName"), Text(root, "AppName"), appName)
            ?? appName;
        var workingDirectory = ResolveDirectory(
            installDirectory, Text(root, "LaunchWorkingDirectory"))
            ?? Path.GetDirectoryName(executable);
        var arguments = Arguments(root);
        var windowsTarget = executable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
        var wine = windowsTarget && !OperatingSystem.IsWindows();
        var profile = new LocalLaunchProfile(
            "default",
            "Default",
            executable,
            wine ? "wine" : LibraryRunner.Native,
            null,
            workingDirectory,
            null,
            arguments,
            null,
            IsDefault: true,
            RunnerKind: wine ? LibraryRunnerKinds.Wine : LibraryRunnerKinds.Native,
            WineArch: wine ? "win64" : null);
        var id = LibraryImportSupport.UniqueId(
            "epic-" + LibraryImportSupport.Slug(appName), used);
        var platform = windowsTarget
            ? "Windows"
            : executable.EndsWith(".app", StringComparison.OrdinalIgnoreCase)
                ? "macOS"
                : OperatingSystem.IsMacOS()
                    ? "macOS"
                    : OperatingSystem.IsWindows()
                        ? "Windows"
                        : "Linux";
        var game = new LocalGame(
            id,
            name,
            Metadata: new LocalGameMetadata(
                Platform: platform,
                Description: Text(root, "Description"),
                Source: Source,
                SourceId: appName),
            Artwork: Artwork(installDirectory),
            Profiles: [profile],
            Categories: ["Epic Games"],
            AddedAt: DateTimeOffset.UtcNow);
        return new LibraryImportCandidate(
            game,
            $"Epic manifest {appName}; the manifest owns the installed files.");
    }

    private static string? ResolveExecutable(string installDirectory, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var relative = value
            .Replace('\\', Path.DirectorySeparatorChar)
            .Replace('/', Path.DirectorySeparatorChar);
        var full = Path.IsPathRooted(relative)
            ? relative
            : Path.Combine(installDirectory, relative);
        try
        {
            full = Path.GetFullPath(full);
            return File.Exists(full)
                || Directory.Exists(full)
                    && full.EndsWith(".app", StringComparison.OrdinalIgnoreCase)
                ? full
                : null;
        }
        catch (Exception exception) when (exception is
            ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static string? ResolveDirectory(string installDirectory, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var relative = value
            .Replace('\\', Path.DirectorySeparatorChar)
            .Replace('/', Path.DirectorySeparatorChar);
        var full = Path.IsPathRooted(relative)
            ? relative
            : Path.Combine(installDirectory, relative);
        try
        {
            full = Path.GetFullPath(full);
            return Directory.Exists(full) ? full : null;
        }
        catch (Exception exception) when (exception is
            ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static string? Arguments(JsonElement root)
    {
        var value = LibraryImportSupport.FirstText(
            Text(root, "LaunchParameters"), Text(root, "LaunchCommand"));
        if (string.IsNullOrWhiteSpace(value))
            return null;
        // Epic sometimes stores a launcher URI in LaunchCommand; a URI is not an argv fragment.
        return value.Contains("://", StringComparison.Ordinal) ? null : value.Trim();
    }

    private static bool Bool(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value)
        && value.ValueKind is JsonValueKind.True;

    private static string? Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static LocalGameArtwork Artwork(string directory)
    {
        static string? Find(string path, string role) =>
            LibraryImportSupport.FindNamedFile(
                path, role, ".jpg", ".png", ".jpeg", ".webp");
        return new LocalGameArtwork(
            Logo: Find(directory, "logo"),
            Cover: Find(directory, "cover"),
            Banner: Find(directory, "banner"),
            Hero: Find(directory, "hero"),
            Icon: Find(directory, "icon"));
    }
}

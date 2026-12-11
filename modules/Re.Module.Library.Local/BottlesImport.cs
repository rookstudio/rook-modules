using Re.Module.Sdk;

namespace Re.Module.Library.Local;

/// <summary>Reads Bottles' bottle metadata and external programs. Bottles owns the prefix and
/// runner; the local recipe keeps the prefix explicit and never changes the bottle.</summary>
internal static class BottlesImport
{
    internal const string Source = "bottles";

    internal static IReadOnlyList<LibraryImportCandidate> Discover(ModuleOptions options)
    {
        var configured = LibraryImportSupport.Setting(options, "RL_BOTTLES_ROOT");
        var root = configured is not null
            ? LibraryImportSupport.ExistingDirectory(configured)
            : DefaultRoots().Select(LibraryImportSupport.ExistingDirectory)
                .FirstOrDefault(path => path is not null);
        if (root is null)
        {
            throw new LibraryImportException(
                LocalGameErrors.ImportSourceMissing,
                configured is null
                    ? "No Bottles root was found. Install Bottles or set RL_BOTTLES_ROOT."
                    : $"Bottles root not found at {configured}.");
        }

        var candidates = new List<LibraryImportCandidate>();
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var bottle in SafeDirectories(root))
        {
            var metadata = Path.Combine(bottle, "bottle.yml");
            if (!File.Exists(metadata))
                continue;
            try
            {
                ReadBottle(bottle, metadata, used, candidates);
            }
            catch (Exception exception) when (exception is
                IOException or UnauthorizedAccessException or InstallerException
                or FormatException or ArgumentException)
            {
                candidates.Add(new LibraryImportCandidate(
                    new LocalGame(
                        "bottles-" + LibraryImportSupport.Slug(Path.GetFileName(bottle)),
                        "Bottles: " + Path.GetFileName(bottle),
                        Profiles: []),
                    $"Could not read {metadata}: {exception.Message}"));
            }
        }

        return candidates;
    }

    private static void ReadBottle(
        string bottle,
        string metadata,
        HashSet<string> used,
        List<LibraryImportCandidate> candidates)
    {
        var root = LibraryImportSupport.Map(YamlSubset.Parse(File.ReadAllText(metadata)));
        var bottleName = LibraryImportSupport.Text(root, "Name")
            ?? Path.GetFileName(bottle);
        var bottlePath = LibraryImportSupport.ExistingDirectory(
            LibraryImportSupport.Text(root, "Path")) ?? bottle;
        var architecture = LibraryImportSupport.Text(root, "Arch")
            ?? LibraryImportSupport.Text(root, "WineArch");
        if (architecture is not ("win32" or "win64"))
            architecture = "win64";
        var programs = LibraryImportSupport.Map(
            LibraryImportSupport.Value(root, "External_Programs"));
        if (programs is null)
            return;

        foreach (var pair in programs)
        {
            var program = LibraryImportSupport.Map(pair.Value);
            if (program is null)
                continue;
            var name = LibraryImportSupport.Text(program, "name") ?? pair.Key;
            var executable = ProgramExecutable(
                bottlePath,
                LibraryImportSupport.Text(program, "path"),
                LibraryImportSupport.Text(program, "executable"));
            if (executable is null)
            {
                candidates.Add(Skipped(
                    bottleName,
                    name,
                    $"Bottles program '{name}' has no executable inside the bottle."));
                continue;
            }

            var id = LibraryImportSupport.UniqueId(
                "bottles-" + LibraryImportSupport.Slug(bottleName)
                + "-" + LibraryImportSupport.Slug(name),
                used);
            var arguments = LibraryImportSupport.Text(program, "arguments", "args");
            var working = LibraryImportSupport.DirectoryPath(
                LibraryImportSupport.Text(program, "working_dir", "workingDir"))
                ?? Path.GetDirectoryName(executable);
            var profile = new LocalLaunchProfile(
                "default",
                "Default",
                executable,
                "wine",
                null,
                working,
                bottlePath,
                string.IsNullOrWhiteSpace(arguments) ? null : arguments.Trim(),
                null,
                IsDefault: true,
                RunnerKind: LibraryRunnerKinds.Wine,
                WineArch: architecture);
            var icon = LibraryImportSupport.ExistingFile(
                LibraryImportSupport.Text(program, "icon"));
            var game = new LocalGame(
                id,
                name,
                Metadata: new LocalGameMetadata(
                    Platform: "Windows",
                    Source: Source,
                    SourceId: bottleName + "/" + name),
                Artwork: new LocalGameArtwork(Icon: icon, Logo: icon),
                Profiles: [profile],
                Categories: ["Bottles"],
                AddedAt: DateTimeOffset.UtcNow);
            candidates.Add(new LibraryImportCandidate(
                game,
                $"Bottles bottle '{bottleName}'; prefix and Wine arch copied."));
        }
    }

    private static string? ProgramExecutable(
        string bottlePath,
        string? path,
        string? executable)
    {
        var pathText = path?.Trim();
        var executableText = executable?.Trim();
        if (!string.IsNullOrWhiteSpace(executableText))
        {
            if (Path.IsPathRooted(executableText))
            {
                var local = LibraryImportSupport.ExistingFile(executableText);
                if (local is not null)
                    return local;
            }

            if (!string.IsNullOrWhiteSpace(pathText))
            {
                var directory = LibraryImportSupport.DirectoryPath(pathText);
                if (directory is not null && Directory.Exists(directory))
                {
                    var combined = LibraryImportSupport.ExistingFile(
                        Path.Combine(directory, executableText));
                    if (combined is not null)
                        return combined;
                }
            }
        }

        if (string.IsNullOrWhiteSpace(pathText))
            return null;
        if (pathText.Contains(':') || pathText.StartsWith('\\'))
        {
            var windows = LibraryImportSupport.MapWindowsPath(bottlePath, pathText);
            if (windows is null)
                return null;
            if (File.Exists(windows))
                return windows;
            return !string.IsNullOrWhiteSpace(executableText)
                ? LibraryImportSupport.ExistingFile(Path.Combine(windows, executableText))
                : null;
        }

        var direct = LibraryImportSupport.ExistingFile(pathText);
        if (direct is not null)
            return direct;
        if (Path.IsPathRooted(pathText))
            return null;
        var relative = LibraryImportSupport.ExistingFile(Path.Combine(bottlePath, pathText));
        if (relative is not null)
            return relative;
        return !string.IsNullOrWhiteSpace(executableText)
            ? LibraryImportSupport.ExistingFile(Path.Combine(pathText, executableText))
            : null;
    }

    private static LibraryImportCandidate Skipped(
        string bottle,
        string program,
        string detail) =>
        new(
            new LocalGame(
                "bottles-" + LibraryImportSupport.Slug(bottle)
                + "-" + LibraryImportSupport.Slug(program),
                program,
                Profiles: []),
            detail);

    private static IEnumerable<string> SafeDirectories(string root)
    {
        try
        {
            return Directory.EnumerateDirectories(root)
                .OrderBy(path => path, StringComparer.Ordinal)
                .ToArray();
        }
        catch (Exception exception) when (exception is
            IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static IReadOnlyList<string> DefaultRoots() =>
    [
        Path.Combine(LibraryImportSupport.Xdg("XDG_DATA_HOME", ".local/share"), "bottles", "bottles"),
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".var/app/com.usebottles.bottles/data/bottles/bottles"),
    ];
}

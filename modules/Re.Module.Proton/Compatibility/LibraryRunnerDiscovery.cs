using Re.Module.Sdk;
using Re.Steam;

namespace Re.Module.Proton.Compatibility;

/// <summary>One runner or wrapper found on this machine. Discovery only stats files; it never
/// starts a runner or downloads one.</summary>
internal sealed record DiscoveredRunner(
    string Id,
    string Name,
    string Kind,
    string Path,
    string Source,
    string? Version);

/// <summary>The discovered runner set a list command and a future settings page read.</summary>
internal sealed record LibraryRunnerList(IReadOnlyList<DiscoveredRunner> Runners);

/// <summary>Read-only discovery of system, Steam and Lutris runners. Managed downloads are a
/// separate slice; this file deliberately has no network or process side effects.</summary>
internal static class LibraryRunnerDiscovery
{
    internal static IReadOnlyList<DiscoveredRunner> Discover(ModuleOptions options)
    {
        var found = new List<DiscoveredRunner>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void Add(string id, string name, string kind, string path, string source, string? version)
        {
            if (string.IsNullOrWhiteSpace(path))
                return;
            string full;
            try
            {
                full = Path.GetFullPath(path);
            }
            catch (Exception exception) when (exception is
                ArgumentException or NotSupportedException or PathTooLongException)
            {
                return;
            }

            if (!File.Exists(full) || !seen.Add(full))
                return;
            found.Add(new DiscoveredRunner(id, name, kind, full, source, version));
        }

        void AddOnPath(string command, string kind)
        {
            var path = LibraryRunner.FindProgram(command);
            if (path is not null)
                Add(command, command, kind, path, "PATH", null);
        }

        AddOnPath("wine", LibraryRunnerKinds.Wine);
        AddOnPath("wine64", LibraryRunnerKinds.Wine);
        AddOnPath("proton", LibraryRunnerKinds.Proton);
        AddOnPath("retroarch", LibraryRunnerKinds.Emulator);
        AddOnPath("dolphin-emu", LibraryRunnerKinds.Emulator);
        AddOnPath("pcsx2", LibraryRunnerKinds.Emulator);
        AddOnPath("scummvm", LibraryRunnerKinds.Emulator);
        AddOnPath("dosbox", LibraryRunnerKinds.Emulator);
        AddOnPath("winetricks", "tool");
        AddOnPath("gamescope", "wrapper");
        AddOnPath("gamemoderun", "wrapper");
        AddOnPath("mangohud", "wrapper");
        AddOnPath("prime-run", "wrapper");

        AddSteamProton(options, Add);
        AddLutrisWine(options, Add);
        return found
            .OrderBy(runner => runner.Kind, StringComparer.Ordinal)
            .ThenBy(runner => runner.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(runner => runner.Path, StringComparer.Ordinal)
            .ToArray();
    }

    private static void AddSteamProton(
        ModuleOptions options,
        Action<string, string, string, string, string, string?> add)
    {
        var root = SteamEnvironment.FindRoot(
            new SteamDiscoveryOptions(
                Root: options.Setting("RL_STEAM_ROOT")
                    ?? options.Setting("RELIB_STEAM_ROOT"),
                Home: options.Setting("RL_STEAM_HOME")));
        if (string.IsNullOrWhiteSpace(root))
            return;

        var common = Path.Combine(root, "steamapps", "common");
        if (Directory.Exists(common))
        {
            foreach (var directory in SafeDirectories(common))
            {
                var name = Path.GetFileName(directory);
                if (!name.StartsWith("Proton", StringComparison.OrdinalIgnoreCase))
                    continue;
                var proton = Path.Combine(directory, "proton");
                if (File.Exists(proton))
                    add("steam-" + Slug(name), name, LibraryRunnerKinds.Proton, proton,
                        "Steam", VersionOf(name));
            }
        }

        var compatibility = Path.Combine(root, "compatibilitytools.d");
        if (Directory.Exists(compatibility))
        {
            foreach (var directory in SafeDirectories(compatibility))
            {
                var name = Path.GetFileName(directory);
                var proton = Path.Combine(directory, "proton");
                if (!File.Exists(proton))
                    continue;
                add("steam-compat-" + Slug(name), name, LibraryRunnerKinds.Proton, proton,
                    "Steam compatibilitytools.d", VersionOf(name));
            }
        }
    }

    private static void AddLutrisWine(
        ModuleOptions options,
        Action<string, string, string, string, string, string?> add)
    {
        var root = options.Setting("RL_LUTRIS_DATA")
            ?? Path.Combine(Xdg("XDG_DATA_HOME", ".local/share"), "lutris");
        var runners = Path.Combine(root, "runners", "wine");
        if (!Directory.Exists(runners))
            return;
        foreach (var directory in SafeDirectories(runners))
        {
            var version = Path.GetFileName(directory);
            var wine = Path.Combine(directory, "bin", "wine");
            if (File.Exists(wine))
                add("lutris-wine-" + Slug(version), version, LibraryRunnerKinds.Wine, wine,
                    "Lutris", version);
            var wine64 = Path.Combine(directory, "bin", "wine64");
            if (File.Exists(wine64))
                add("lutris-wine64-" + Slug(version), version + " (64)", LibraryRunnerKinds.Wine,
                    wine64, "Lutris", version);
        }
    }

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

    private static string? VersionOf(string name)
    {
        var trimmed = name.Trim();
        return trimmed.Length == 0 ? null : trimmed;
    }

    private static string Slug(string value)
    {
        var slug = new string(value.ToLowerInvariant()
            .Select(character => char.IsAsciiLetterOrDigit(character)
                || character is '.' or '_' or '-'
                ? character
                : '-')
            .ToArray()).Trim('-');
        return slug.Length == 0 ? "runner" : slug;
    }

    private static string Xdg(string name, string fallback)
    {
        var value = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(value)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), fallback)
            : value;
    }
}

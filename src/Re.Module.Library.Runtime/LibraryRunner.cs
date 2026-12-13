using System.Diagnostics;
using System.Runtime.InteropServices;
using Re.Product;

namespace Re.Module.Library.Runtime;

/// <summary>One game's local readiness, derived from the same recipe a launch would use.</summary>
public sealed record LocalReadiness(
    bool ExecutableFound,
    bool RunnerFound,
    bool WorkingDirectoryFound,
    bool PrefixFound,
    bool Ready,
    string Summary);

/// <summary>One fully expanded launch, ready to become a <see cref="ProcessStartInfo"/>.</summary>
public sealed record LocalLaunchSpec(
    string Program,
    IReadOnlyList<string> Arguments,
    string? WorkingDirectory,
    IReadOnlyDictionary<string, string> Environment,
    string Display);

/// <summary>The stable runner kinds a profile can name.</summary>
public static class LibraryRunnerKinds
{
    public const string Native = "native";
    public const string Wine = "wine";
    public const string Proton = "proton";
    public const string Emulator = "emulator";
    public const string Custom = "custom";

    public static bool IsKnown(string? kind) =>
        kind is Native or Wine or Proton or Emulator or Custom;

    public static string Normalize(string? kind) =>
        string.IsNullOrWhiteSpace(kind) ? Custom : kind.Trim().ToLowerInvariant();

    /// <summary>Whether this runner kind has a meaningful implementation on the current host.
    /// Proton is a Linux compatibility layer; Wine is meaningful on Linux and macOS, but not as a
    /// normal Windows game runner.</summary>
    public static bool IsSupportedOnCurrentHost(string? kind) =>
        IsSupportedOn(kind, OperatingSystem.IsWindows()
            ? OSPlatform.Windows
            : OperatingSystem.IsMacOS()
                ? OSPlatform.OSX
                : OSPlatform.Linux);

    public static bool IsSupportedOn(string? kind, OSPlatform platform) =>
        Normalize(kind) switch
        {
            Proton => platform == OSPlatform.Linux,
            Wine => platform != OSPlatform.Windows,
            _ => true,
        };

    public static string UnsupportedMessage(string? kind) =>
        Normalize(kind) == Proton
            ? "Proton profiles are Linux-only; use a native or custom runner on this host."
            : Normalize(kind) == Wine
                ? "Wine profiles are not supported on Windows; use a native or custom runner."
                : $"Runner kind '{kind}' is not supported on this host.";

    public static string Infer(string? runner, string? requested)
    {
        if (!string.IsNullOrWhiteSpace(requested))
            return Normalize(requested);
        if (string.IsNullOrWhiteSpace(runner)
            || runner.Equals(LibraryRunner.Native, StringComparison.OrdinalIgnoreCase))
            return Native;
        var name = Path.GetFileNameWithoutExtension(runner).ToLowerInvariant();
        return name.Contains("proton", StringComparison.Ordinal)
            ? Proton
            : name.Contains("wine", StringComparison.Ordinal)
                ? Wine
                : Custom;
    }
}

/// <summary>The runner seam: direct native starts, or an external runner such as Wine, Proton,
/// RetroArch or a wrapper script. The game executable is passed as one argument, never shell
/// interpolated.</summary>
public static class LibraryRunner
{
    public const string Native = LibraryRunnerKinds.Native;

    public static LocalReadiness Inspect(LocalLaunchProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var kind = Kind(profile);
        var runner = RunnerFor(kind, profile.Runner);
        var supported = LibraryRunnerKinds.IsSupportedOnCurrentHost(kind);
        var native = kind.Equals(LibraryRunnerKinds.Native, StringComparison.Ordinal)
            || runner.Equals(Native, StringComparison.OrdinalIgnoreCase);
        // A non-native runner receives the game file as an argument. Wine/Proton game files are
        // Windows PE files and are normally not executable Unix files, so only the runner itself
        // needs the execute bit; the game file only has to exist.
        var executableFound = native
            ? ProgramExists(profile.Executable)
            : FileOrPathExists(profile.Executable);
        var missingWrapper = profile.WrappersOrEmpty.FirstOrDefault(wrapper => !ProgramExists(wrapper));
        var runnerFound = (native || ProgramExists(runner)) && missingWrapper is null;
        var workingDirectoryFound = string.IsNullOrWhiteSpace(profile.WorkingDirectory)
            || Directory.Exists(profile.WorkingDirectory);
        var prefixFound = string.IsNullOrWhiteSpace(profile.Prefix)
            || Directory.Exists(profile.Prefix);
        var ready = supported && executableFound && runnerFound && workingDirectoryFound;
        var summary = !supported
            ? LibraryRunnerKinds.UnsupportedMessage(kind)
            : !executableFound
                ? $"Executable not found: {profile.Executable}"
                : missingWrapper is not null
                    ? $"Wrapper not found: {missingWrapper}"
                    : !runnerFound
                        ? $"Runner not found: {runner}"
                        : !workingDirectoryFound
                            ? $"Working directory not found: {profile.WorkingDirectory}"
                            : native
                                ? "Ready; starts the executable directly."
                                : $"Ready; starts through {runner}.";
        return new LocalReadiness(
            executableFound, runnerFound, workingDirectoryFound, prefixFound, ready, summary);
    }

    public static LocalLaunchSpec Build(
        LocalLaunchProfile profile,
        IReadOnlyList<string> extraArguments)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(extraArguments);
        var kind = Kind(profile);
        var runner = RunnerFor(kind, profile.Runner);
        var gameArguments = LibraryText.Split(profile.Arguments);
        var arguments = new List<string>();
        var program = profile.Executable;
        var macBundle = kind.Equals(LibraryRunnerKinds.Native, StringComparison.Ordinal)
            ? MacBundle(profile.Executable)
            : null;
        if (macBundle is not null)
        {
            // A bundle is a directory. `open -W` is the macOS launcher that gives the app its
            // bundle identity and still lets the platform supervise one process tree.
            program = "/usr/bin/open";
            arguments.Add("-W");
            arguments.Add("-a");
            arguments.Add(macBundle);
            if (gameArguments.Count > 0 || extraArguments.Count > 0)
            {
                arguments.Add("--args");
                arguments.AddRange(gameArguments);
                arguments.AddRange(extraArguments);
            }
        }
        else
        {
            if (!kind.Equals(LibraryRunnerKinds.Native, StringComparison.Ordinal))
            {
                program = runner;
                if (kind.Equals(LibraryRunnerKinds.Proton, StringComparison.Ordinal)
                    && string.IsNullOrWhiteSpace(profile.RunnerArguments))
                {
                    arguments.Add("run");
                }
                else
                {
                    arguments.AddRange(LibraryText.Split(profile.RunnerArguments));
                }

                arguments.Add(profile.Executable);
            }

            arguments.AddRange(gameArguments);
            arguments.AddRange(extraArguments);
        }

        var environment = new Dictionary<string, string>(
            profile.EnvironmentOrEmpty, StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(profile.Prefix))
        {
            environment["WINEPREFIX"] = profile.Prefix;
            if (kind.Equals(LibraryRunnerKinds.Proton, StringComparison.Ordinal))
                environment["STEAM_COMPAT_DATA_PATH"] = profile.Prefix;
        }

        if (kind.Equals(LibraryRunnerKinds.Wine, StringComparison.Ordinal)
            && !string.IsNullOrWhiteSpace(profile.WineArch))
        {
            environment["WINEARCH"] = profile.WineArch;
        }

        if (profile.DllOverridesOrEmpty.Count > 0)
        {
            environment["WINEDLLOVERRIDES"] = string.Join(
                ';',
                profile.DllOverridesOrEmpty
                    .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                    .Select(pair => pair.Key + "=" + pair.Value));
        }

        foreach (var wrapper in profile.WrappersOrEmpty.Reverse())
        {
            arguments.Insert(0, program);
            program = wrapper;
        }

        var workingDirectory = string.IsNullOrWhiteSpace(profile.WorkingDirectory)
            ? DirectoryOf(profile.Executable)
            : profile.WorkingDirectory;
        return new LocalLaunchSpec(
            program,
            arguments,
            workingDirectory,
            environment,
            LibraryText.Command(program, arguments));
    }

    /// <summary>Builds the one command that initializes a Wine prefix. Proton owns its prefix
    /// creation through <c>proton run</c>, so only a Wine profile can be initialized here.</summary>
    public static LocalLaunchSpec BuildPrefixInit(LocalLaunchProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (Kind(profile) != LibraryRunnerKinds.Wine)
        {
            throw new InvalidOperationException(
                "Only a wine profile can initialize a prefix with wineboot.");
        }

        if (string.IsNullOrWhiteSpace(profile.Prefix))
            throw new InvalidOperationException("The profile has no prefix.");

        var program = string.IsNullOrWhiteSpace(profile.Runner) ? "wine" : profile.Runner;
        var arguments = new List<string> { "wineboot", "-u" };
        var environment = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["WINEPREFIX"] = profile.Prefix,
        };
        if (!string.IsNullOrWhiteSpace(profile.WineArch))
            environment["WINEARCH"] = profile.WineArch;
        return new LocalLaunchSpec(
            program,
            arguments,
            profile.Prefix,
            environment,
            LibraryText.Command(program, arguments));
    }

    /// <summary>Builds a Wine/Proton configuration tool launch without the game executable.
    /// Wine runs <c>winecfg</c>/<c>regedit</c> directly; Proton inserts its default <c>run</c>
    /// command, matching a game launch.</summary>
    public static LocalLaunchSpec BuildTool(
        LocalLaunchProfile profile,
        string tool,
        string? file = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (string.IsNullOrWhiteSpace(tool))
            throw new ArgumentException("A tool name is required.", nameof(tool));
        var kind = Kind(profile);
        if (kind is not (LibraryRunnerKinds.Wine or LibraryRunnerKinds.Proton))
            throw new InvalidOperationException("Prefix tools require a wine or proton profile.");
        if (string.IsNullOrWhiteSpace(profile.Prefix))
            throw new InvalidOperationException("The profile has no prefix.");

        var program = RunnerFor(kind, profile.Runner);
        var arguments = new List<string>();
        if (kind == LibraryRunnerKinds.Proton)
        {
            if (string.IsNullOrWhiteSpace(profile.RunnerArguments))
                arguments.Add("run");
            else
                arguments.AddRange(LibraryText.Split(profile.RunnerArguments));
        }

        arguments.Add(tool);
        if (!string.IsNullOrWhiteSpace(file))
            arguments.Add(file);
        return new LocalLaunchSpec(
            program,
            arguments,
            profile.Prefix,
            ToolEnvironment(profile, kind),
            LibraryText.Command(program, arguments));
    }

    /// <summary>Builds a winetricks launch. Wine is passed through <c>WINE</c> so winetricks uses
    /// the same managed or discovered runner as the profile.</summary>
    public static LocalLaunchSpec BuildWinetricks(
        LocalLaunchProfile profile,
        IReadOnlyList<string> verbs,
        string program)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(verbs);
        if (Kind(profile) != LibraryRunnerKinds.Wine)
            throw new InvalidOperationException("winetricks requires a wine profile.");
        if (verbs.Count == 0)
            throw new ArgumentException("At least one winetricks verb is required.", nameof(verbs));
        if (string.IsNullOrWhiteSpace(profile.Prefix))
            throw new InvalidOperationException("The profile has no prefix.");

        var environment = ToolEnvironment(profile, LibraryRunnerKinds.Wine);
        environment["WINE"] = LibraryRunner.FindProgram(
            RunnerFor(LibraryRunnerKinds.Wine, profile.Runner))
            ?? RunnerFor(LibraryRunnerKinds.Wine, profile.Runner);
        return new LocalLaunchSpec(
            program,
            verbs,
            profile.Prefix,
            environment,
            LibraryText.Command(program, verbs));
    }

    public static bool ToolRunnerAvailable(LocalLaunchProfile profile)
    {
        var kind = Kind(profile);
        return kind is LibraryRunnerKinds.Wine or LibraryRunnerKinds.Proton
            && ProgramExists(RunnerFor(kind, profile.Runner));
    }

    private static Dictionary<string, string> ToolEnvironment(
        LocalLaunchProfile profile,
        string kind)
    {
        var environment = new Dictionary<string, string>(
            profile.EnvironmentOrEmpty, StringComparer.Ordinal)
        {
            ["WINEPREFIX"] = profile.Prefix!,
        };
        if (kind == LibraryRunnerKinds.Proton)
            environment["STEAM_COMPAT_DATA_PATH"] = profile.Prefix!;
        if (kind == LibraryRunnerKinds.Wine
            && !string.IsNullOrWhiteSpace(profile.WineArch))
            environment["WINEARCH"] = profile.WineArch;
        if (profile.DllOverridesOrEmpty.Count > 0)
        {
            environment["WINEDLLOVERRIDES"] = string.Join(
                ';',
                profile.DllOverridesOrEmpty
                    .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                    .Select(pair => pair.Key + "=" + pair.Value));
        }

        return environment;
    }

    public static ProcessStartInfo StartInfo(LocalLaunchSpec spec)
    {
        var start = new ProcessStartInfo(spec.Program)
        {
            UseShellExecute = false,
        };
        if (!string.IsNullOrWhiteSpace(spec.WorkingDirectory))
            start.WorkingDirectory = spec.WorkingDirectory;
        foreach (var argument in spec.Arguments)
            start.ArgumentList.Add(argument);
        foreach (var (key, value) in spec.Environment)
            start.Environment[key] = value;
        return start;
    }

    public static string Kind(LocalLaunchProfile profile) =>
        LibraryRunnerKinds.Infer(profile.Runner, profile.RunnerKind);

    public static string RunnerFor(string kind, string? runner) =>
        !string.IsNullOrWhiteSpace(runner)
            ? runner
            : kind switch
            {
                LibraryRunnerKinds.Wine => "wine",
                LibraryRunnerKinds.Proton => "proton",
                _ => Native,
            };

    public static bool ProgramExists(string value) => FindProgram(value) is not null;

    public static string? FindProgram(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        if (HasPathSeparator(value))
            return IsExecutable(value) ? Path.GetFullPath(value) : null;
        if (File.Exists(value))
            return IsExecutable(value) ? Path.GetFullPath(value) : null;
        var path = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(path))
            return null;
        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(directory, value);
            if (IsExecutable(candidate))
                return Path.GetFullPath(candidate);
            if (OperatingSystem.IsWindows() && IsExecutable(candidate + ".exe"))
                return Path.GetFullPath(candidate + ".exe");
        }

        return null;
    }

    private static bool FileOrPathExists(string value) =>
        Lookup(value, requireExecutable: false);

    private static bool Lookup(string value, bool requireExecutable)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;
        if (HasPathSeparator(value))
            return requireExecutable ? IsExecutable(value) : File.Exists(value);
        if (File.Exists(value))
            return !requireExecutable || IsExecutable(value);
        var path = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(path))
            return false;
        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(directory, value);
            if (Exists(candidate))
                return true;
            if (OperatingSystem.IsWindows() && Exists(candidate + ".exe"))
                return true;
        }

        return false;

        bool Exists(string candidate) =>
            requireExecutable ? IsExecutable(candidate) : File.Exists(candidate);
    }

    private static bool IsExecutable(string path)
    {
        if (OperatingSystem.IsMacOS()
            && path.EndsWith(".app", StringComparison.OrdinalIgnoreCase)
            && Directory.Exists(path))
        {
            return true;
        }

        if (!File.Exists(path))
            return false;
        if (OperatingSystem.IsWindows())
            return true;
        try
        {
            var mode = File.GetUnixFileMode(path);
            return (mode & (UnixFileMode.UserExecute
                | UnixFileMode.GroupExecute
                | UnixFileMode.OtherExecute)) != 0;
        }
        catch (Exception exception) when (exception is
            IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // A file the platform cannot stat is still a useful recipe; let Process.Start report
            // the exact failure rather than pretending the path is absent.
            return true;
        }
    }

    private static string? MacBundle(string executable)
    {
        if (!OperatingSystem.IsMacOS())
            return null;
        if (executable.EndsWith(".app", StringComparison.OrdinalIgnoreCase)
            && Directory.Exists(executable))
        {
            return Path.GetFullPath(executable);
        }

        var current = Path.GetDirectoryName(Path.GetFullPath(executable));
        while (!string.IsNullOrWhiteSpace(current))
        {
            if (current.EndsWith(".app", StringComparison.OrdinalIgnoreCase)
                && Directory.Exists(current))
            {
                return current;
            }
            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrWhiteSpace(parent) || parent == current)
                break;
            current = parent;
        }
        return null;
    }

    private static string? DirectoryOf(string executable) =>
        HasPathSeparator(executable) ? Path.GetDirectoryName(executable) : null;

    private static bool HasPathSeparator(string value) =>
        value.Contains(Path.DirectorySeparatorChar)
        || value.Contains(Path.AltDirectorySeparatorChar);
}

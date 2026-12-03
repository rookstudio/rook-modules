using System.Diagnostics;

namespace Re.Module.Library;

/// <summary>One game's local readiness, derived from the same recipe a launch would use.</summary>
internal sealed record LocalReadiness(
    bool ExecutableFound,
    bool RunnerFound,
    bool WorkingDirectoryFound,
    bool PrefixFound,
    bool Ready,
    string Summary);

/// <summary>One fully expanded launch, ready to become a <see cref="ProcessStartInfo"/>.</summary>
internal sealed record LocalLaunchSpec(
    string Program,
    IReadOnlyList<string> Arguments,
    string? WorkingDirectory,
    IReadOnlyDictionary<string, string> Environment,
    string Display);

/// <summary>The runner seam: direct native starts, or any external runner such as Wine, Proton,
/// RetroArch or a wrapper script. The game executable is passed as one argument, never shell
/// interpolated.</summary>
internal static class LibraryRunner
{
    internal const string Native = "native";

    internal static LocalReadiness Inspect(LocalLaunchProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var runner = string.IsNullOrWhiteSpace(profile.Runner) ? Native : profile.Runner;
        var native = runner.Equals(Native, StringComparison.OrdinalIgnoreCase);
        // A non-native runner receives the game file as an argument. Wine/Proton game files are
        // Windows PE files and are normally not executable Unix files, so only the runner itself
        // needs the execute bit; the game file only has to exist.
        var executableFound = native
            ? ProgramExists(profile.Executable)
            : FileOrPathExists(profile.Executable);
        var runnerFound = native || ProgramExists(runner);
        var workingDirectoryFound = string.IsNullOrWhiteSpace(profile.WorkingDirectory)
            || Directory.Exists(profile.WorkingDirectory);
        var prefixFound = string.IsNullOrWhiteSpace(profile.Prefix)
            || Directory.Exists(profile.Prefix);
        var ready = executableFound && runnerFound && workingDirectoryFound;
        var summary = !executableFound
            ? $"Executable not found: {profile.Executable}"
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

    internal static LocalLaunchSpec Build(
        LocalLaunchProfile profile,
        IReadOnlyList<string> extraArguments)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(extraArguments);
        var runner = string.IsNullOrWhiteSpace(profile.Runner) ? Native : profile.Runner;
        var gameArguments = LibraryText.Split(profile.Arguments);
        var arguments = new List<string>();
        var program = profile.Executable;
        if (!runner.Equals(Native, StringComparison.OrdinalIgnoreCase))
        {
            program = runner;
            arguments.AddRange(LibraryText.Split(profile.RunnerArguments));
            arguments.Add(profile.Executable);
        }

        arguments.AddRange(gameArguments);
        arguments.AddRange(extraArguments);

        var environment = new Dictionary<string, string>(
            profile.EnvironmentOrEmpty, StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(profile.Prefix))
            environment["WINEPREFIX"] = profile.Prefix;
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

    internal static ProcessStartInfo StartInfo(LocalLaunchSpec spec)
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

    internal static bool ProgramExists(string value) => Lookup(value, requireExecutable: true);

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

    private static string? DirectoryOf(string executable) =>
        HasPathSeparator(executable) ? Path.GetDirectoryName(executable) : null;

    private static bool HasPathSeparator(string value) =>
        value.Contains(Path.DirectorySeparatorChar)
        || value.Contains(Path.AltDirectorySeparatorChar);
}

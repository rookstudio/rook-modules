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

    internal static LocalReadiness Inspect(LocalGame game)
    {
        var executableFound = ProgramExists(game.Executable);
        var runner = string.IsNullOrWhiteSpace(game.Runner) ? Native : game.Runner;
        var runnerFound = runner.Equals(Native, StringComparison.OrdinalIgnoreCase)
            || ProgramExists(runner);
        var workingDirectoryFound = string.IsNullOrWhiteSpace(game.WorkingDirectory)
            || Directory.Exists(game.WorkingDirectory);
        var prefixFound = string.IsNullOrWhiteSpace(game.Prefix)
            || Directory.Exists(game.Prefix);
        var ready = executableFound && runnerFound && workingDirectoryFound;
        var summary = !executableFound
            ? $"Executable not found: {game.Executable}"
            : !runnerFound
                ? $"Runner not found: {runner}"
                : !workingDirectoryFound
                    ? $"Working directory not found: {game.WorkingDirectory}"
                    : runner.Equals(Native, StringComparison.OrdinalIgnoreCase)
                        ? "Ready; starts the executable directly."
                        : $"Ready; starts through {runner}.";
        return new LocalReadiness(
            executableFound, runnerFound, workingDirectoryFound, prefixFound, ready, summary);
    }

    internal static LocalLaunchSpec Build(LocalGame game, IReadOnlyList<string> extraArguments)
    {
        ArgumentNullException.ThrowIfNull(extraArguments);
        var runner = string.IsNullOrWhiteSpace(game.Runner) ? Native : game.Runner;
        var gameArguments = LibraryText.Split(game.Arguments);
        var arguments = new List<string>();
        var program = game.Executable;
        if (!runner.Equals(Native, StringComparison.OrdinalIgnoreCase))
        {
            program = runner;
            arguments.AddRange(LibraryText.Split(game.RunnerArguments));
            arguments.Add(game.Executable);
        }

        arguments.AddRange(gameArguments);
        arguments.AddRange(extraArguments);

        var environment = new Dictionary<string, string>(
            game.EnvironmentOrEmpty, StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(game.Prefix))
            environment["WINEPREFIX"] = game.Prefix;
        var workingDirectory = string.IsNullOrWhiteSpace(game.WorkingDirectory)
            ? DirectoryOf(game.Executable)
            : game.WorkingDirectory;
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

    internal static bool ProgramExists(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;
        if (HasPathSeparator(value))
            return File.Exists(value);
        var path = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(path))
            return false;
        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(directory, value);
            if (File.Exists(candidate)
                || (OperatingSystem.IsWindows() && File.Exists(candidate + ".exe")))
                return true;
        }

        return false;
    }

    private static string? DirectoryOf(string executable) =>
        HasPathSeparator(executable) ? Path.GetDirectoryName(executable) : null;

    private static bool HasPathSeparator(string value) =>
        value.Contains(Path.DirectorySeparatorChar)
        || value.Contains(Path.AltDirectorySeparatorChar);
}

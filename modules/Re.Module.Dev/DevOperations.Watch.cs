using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Re.Vocab.Core;

namespace Re.Module.Dev;

internal sealed partial class DevOperations
{
    private async Task<ProductCommandResult> WatchAsync(DevWatchInput input, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(input.Project))
            return ProductCommandResult.Failure("dev watch needs a module directory.");
        var source = Path.GetFullPath(input.Project);
        if (!Directory.Exists(source))
            return ProductCommandResult.Failure($"'{source}' is not a module directory.");
        if (!TryWatchCommand(input.Command, out var command))
        {
            return ProductCommandResult.Failure(
                $"Unknown watch command '{input.Command}'. Use test, check or audit.");
        }
        if (input.Interval is < 1 or > 60)
        {
            return ProductCommandResult.Failure(
                $"--interval must be between 1 and 60 seconds; got "
                + $"{input.Interval.ToString(CultureInfo.InvariantCulture)}.");
        }
        if (input.MaxRuns is < 0 or > 100)
        {
            return ProductCommandResult.Failure(
                "--max-runs must be 0 (unlimited) or 1..100.");
        }
        if (info.ActiveRoot is not { } profile)
        {
            return ProductCommandResult.Failure(
                "dev watch requires an isolated profile. Re-run with "
                + "`rl --profile <dir> dev watch <module>`.");
        }

        var arguments = WatchArguments(command, profile, source);
        var childEnvironment = ChildEnvironment(null);
        var history = new List<DevWatchRun>();
        var transcript = new StringBuilder();
        var fingerprint = DevWatchFingerprint.Compute(source);
        var reason = "new";
        var lastSucceeded = false;
        var cancelled = false;
        var totalRuns = 0;

        while (true)
        {
            var number = ++totalRuns;
            var stopwatch = Stopwatch.StartNew();
            DevProcessResult result;
            try
            {
                result = await DevProcess.RunAsync(
                    info.Executable,
                    arguments,
                    source,
                    childEnvironment,
                    TimeSpan.FromMinutes(30),
                    ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                cancelled = true;
                break;
            }
            stopwatch.Stop();

            lastSucceeded = result.Succeeded;
            var run = new DevWatchRun(
                number, reason, result.ExitCode, stopwatch.Elapsed.TotalMilliseconds);
            history.Add(run);
            if (history.Count > MaximumRunsInResult)
                history.RemoveAt(0);
            var banner = WatchBanner(run);
            AppendBounded(transcript, banner);
            WriteBanner(banner);
            if (!result.Succeeded && result.Output.Trim().Length > 0)
                AppendBounded(transcript, result.Output.TrimEnd());

            if (input.Once || (input.MaxRuns > 0 && totalRuns >= input.MaxRuns))
                return WatchResult(
                    source, command, profile, history, totalRuns, lastSucceeded, false, transcript);

            try
            {
                while (true)
                {
                    await Task.Delay(TimeSpan.FromSeconds(input.Interval), ct).ConfigureAwait(false);
                    var next = DevWatchFingerprint.Compute(source);
                    if (!string.Equals(next, fingerprint, StringComparison.Ordinal))
                    {
                        fingerprint = next;
                        break;
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                cancelled = true;
                break;
            }
            reason = "change";
        }

        return WatchResult(
            source, command, profile, history, totalRuns, true, cancelled, transcript);
    }

    private const int MaximumRunsInResult = 100;
    private const int MaximumTranscriptChars = 256 * 1024;

    private static void AppendBounded(StringBuilder transcript, string text)
    {
        transcript.AppendLine(text);
        if (transcript.Length > MaximumTranscriptChars)
            transcript.Remove(0, transcript.Length - MaximumTranscriptChars);
    }

    private static string[] WatchArguments(string command, string profile, string source) =>
        command switch
        {
            "check" =>
            [
                "--profile", profile, "--no-color", "module", "check", source, "--tests",
            ],
            "audit" =>
            [
                "--profile", profile, "--no-color", "dev", "audit", source, "--tier", "draft",
            ],
            _ =>
            [
                "--profile", profile, "--no-color", "dev", "test", source,
            ],
        };

    private static bool TryWatchCommand(string? value, out string command)
    {
        command = string.IsNullOrWhiteSpace(value) ? "test" : value.Trim().ToLowerInvariant();
        return command is "test" or "check" or "audit";
    }

    private static string WatchBanner(DevWatchRun run) =>
        $"watch #{run.Number} {run.Reason} exit {run.ExitCode} "
        + run.DurationMs.ToString("0", CultureInfo.InvariantCulture) + "ms";

    private static void WriteBanner(string banner)
    {
        try
        {
            Console.Error.WriteLine(banner);
        }
        catch (IOException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static ProductCommandResult WatchResult(
        string source,
        string command,
        string profile,
        IReadOnlyList<DevWatchRun> history,
        int totalRuns,
        bool succeeded,
        bool cancelled,
        StringBuilder transcript)
    {
        var fields = new List<ResultField>
        {
            new("Project", source),
            new("Command", command),
            new("Profile", profile),
            new("Runs", totalRuns.ToString(CultureInfo.InvariantCulture)),
            new("Result", cancelled ? "stopped" : succeeded ? "passed" : "FAILED"),
        };
        foreach (var run in history)
            fields.Add(new ResultField("Run", WatchBanner(run)));
        if (transcript.Length > 0)
            fields.Add(new ResultField("Output", transcript.ToString().TrimEnd()));
        return new ProductCommandResult(
            succeeded,
            fields,
            new DevWatchView(
                source,
                command,
                profile,
                totalRuns,
                succeeded,
                cancelled,
                history.ToArray()))
        {
            Error = succeeded
                ? null
                : new ProductError(
                    "dev.watch-failed",
                    cancelled
                        ? "The watch stopped before passing."
                        : "The watched gate failed."),
        };
    }
}

/// <summary>A metadata-only snapshot of a module source tree. Only paths, byte lengths and
/// last-write ticks participate, so the watcher can notice an edit without hashing file bodies.</summary>
internal static class DevWatchFingerprint
{
    private static readonly HashSet<string> SkippedDirectories = new(
        ["bin", "obj", ".git", "artifacts", "node_modules"],
        StringComparer.OrdinalIgnoreCase);

    public static string Compute(string root)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        var files = new List<string>();
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            string[] entries;
            try
            {
                entries = Directory.GetFileSystemEntries(directory);
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            foreach (var entry in entries)
            {
                if (Directory.Exists(entry))
                {
                    if (SkippedDirectories.Contains(Path.GetFileName(entry)))
                        continue;
                    if (IsLink(entry))
                        continue;
                    pending.Push(entry);
                }
                else
                {
                    files.Add(entry);
                }
            }
        }
        files.Sort(StringComparer.Ordinal);

        var builder = new StringBuilder(files.Count * 64);
        foreach (var path in files)
        {
            FileInfo file;
            try
            {
                file = new FileInfo(path);
                file.Refresh();
                if (!file.Exists)
                    continue;
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            builder.Append(Path.GetRelativePath(root, path)).Append('|')
                .Append(file.Length.ToString(CultureInfo.InvariantCulture)).Append('|')
                .Append(file.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture))
                .Append('\n');
        }
        return Convert.ToHexStringLower(
            SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
    }

    private static bool IsLink(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }
}

/// <summary>One completed watch run.</summary>
internal sealed record DevWatchRun(int Number, string Reason, int ExitCode, double DurationMs);

/// <summary>The typed result of a watch session.</summary>
internal sealed record DevWatchView(
    string Project,
    string Command,
    string Profile,
    int Runs,
    bool Succeeded,
    bool Cancelled,
    IReadOnlyList<DevWatchRun> History)
{
    public int PayloadSchemaVersion { get; init; } = DevPayload.SchemaVersion;
}

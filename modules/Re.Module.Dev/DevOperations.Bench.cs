using System.Diagnostics;
using System.Globalization;
using Re.Vocab.Core;

namespace Re.Module.Dev;

internal sealed partial class DevOperations
{
    private async Task<ProductCommandResult> BenchAsync(DevBenchInput input, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(input.Project))
            return ProductCommandResult.Failure("dev bench needs a module directory.");
        var source = Path.GetFullPath(input.Project);
        if (!Directory.Exists(source))
            return ProductCommandResult.Failure($"'{source}' is not a module directory.");
        if (input.Runs is < 1 or > 10)
            return ProductCommandResult.Failure("--runs must be between 1 and 10.");

        var checkTimes = new List<double>(input.Runs);
        var packTimes = new List<double>(input.Runs);
        long packageBytes = 0;

        for (var run = 1; run <= input.Runs; run++)
        {
            using var workspace = DevWorkspace.Create(keep: false);
            var childEnvironment = ChildEnvironment(null);

            var check = await MeasureAsync(
                [
                    "--profile", workspace.Profile, "--no-color", "module", "check", source,
                ],
                source,
                childEnvironment,
                ct).ConfigureAwait(false);
            if (!check.Result.Succeeded)
                return BenchFailure(source, "check", run, check.Result);
            checkTimes.Add(check.Milliseconds);

            var pack = await MeasureAsync(
                [
                    "--profile", workspace.Profile, "--no-color", "module", "pack", source,
                    "--output", workspace.Packages,
                ],
                source,
                childEnvironment,
                ct).ConfigureAwait(false);
            if (!pack.Result.Succeeded)
                return BenchFailure(source, "pack", run, pack.Result);
            var archive = Directory.EnumerateFiles(workspace.Packages, "*.tar.gz")
                .OrderBy(path => path, StringComparer.Ordinal)
                .FirstOrDefault();
            if (archive is null)
            {
                return BenchFailure(
                    source, "pack", run, pack.Result,
                    "rl module pack produced no archive.");
            }
            packageBytes = new FileInfo(archive).Length;
            packTimes.Add(pack.Milliseconds);
        }

        var checkStats = Summarize(checkTimes);
        var packStats = Summarize(packTimes);
        var stages = new[]
        {
            new DevBenchStageView(
                "check", input.Runs, checkStats.Min, checkStats.Median, checkStats.Max, null),
            new DevBenchStageView(
                "pack", input.Runs, packStats.Min, packStats.Median, packStats.Max, packageBytes),
        };
        return new ProductCommandResult(
            true,
            [
                new ResultField("Project", source),
                new ResultField("Runs", input.Runs.ToString(CultureInfo.InvariantCulture)),
                new ResultField("Check", Describe(checkStats)),
                new ResultField("Pack", Describe(packStats)),
                new ResultField(
                    "Package",
                    packageBytes.ToString(CultureInfo.InvariantCulture) + " bytes"),
            ],
            new DevBenchView(source, input.Runs, stages));
    }

    private async Task<(DevProcessResult Result, double Milliseconds)> MeasureAsync(
        IReadOnlyList<string> arguments,
        string workingDirectory,
        IReadOnlyDictionary<string, string?> environment,
        CancellationToken ct)
    {
        var stopwatch = Stopwatch.StartNew();
        var result = await DevProcess.RunAsync(
            info.Executable,
            arguments,
            workingDirectory,
            environment,
            TimeSpan.FromMinutes(20),
            ct).ConfigureAwait(false);
        stopwatch.Stop();
        return (result, stopwatch.Elapsed.TotalMilliseconds);
    }

    private static BenchStats Summarize(List<double> samples)
    {
        var sorted = samples.Order().ToArray();
        var middle = sorted.Length / 2;
        var median = sorted.Length % 2 == 1
            ? sorted[middle]
            : (sorted[middle - 1] + sorted[middle]) / 2;
        return new BenchStats(sorted[0], median, sorted[^1]);
    }

    private static string Describe(BenchStats stats) =>
        $"min {Milliseconds(stats.Min)} / median {Milliseconds(stats.Median)} / "
        + $"max {Milliseconds(stats.Max)} ms";

    private static string Milliseconds(double value) =>
        value.ToString("0.0", CultureInfo.InvariantCulture);

    private static ProductCommandResult BenchFailure(
        string source,
        string stage,
        int run,
        DevProcessResult result,
        string? error = null)
    {
        var message = error ?? $"The {stage} stage failed on run "
            + run.ToString(CultureInfo.InvariantCulture) + ".";
        return new(
            false,
            [
                new ResultField("Project", source),
                new ResultField("Stage", stage),
                new ResultField("Run", run.ToString(CultureInfo.InvariantCulture)),
                new ResultField("Exit", result.ExitCode.ToString(CultureInfo.InvariantCulture)),
                new ResultField("Output", result.Output),
                new ResultField("Error", message),
            ])
        {
            Error = new ProductError("dev.bench-failed", message),
        };
    }

    private readonly record struct BenchStats(double Min, double Median, double Max);
}

/// <summary>One measured stage. <see cref="PackageBytes"/> is null when the stage produces no
/// archive.</summary>
internal sealed record DevBenchStageView(
    string Stage,
    int Runs,
    double MinMs,
    double MedianMs,
    double MaxMs,
    long? PackageBytes);

/// <summary>The typed result of a check/pack benchmark.</summary>
internal sealed record DevBenchView(
    string Project,
    int Runs,
    IReadOnlyList<DevBenchStageView> Stages)
{
    public int PayloadSchemaVersion { get; init; } = DevPayload.SchemaVersion;
}

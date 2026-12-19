using System.Globalization;
using System.Text.RegularExpressions;
using Re.GameFamilies.Loaders;
using Re.GameKit;

namespace Re.Module.Recipes;

/// <summary>The one read-only diagnostic surface a pack contributes: the newest loader log the
/// family declares. Paths are loader-family facts resolved under the game directory; the module
/// never guesses a game path, never writes and never reaches the network.</summary>
internal static class RecipeDiagnostics
{
    /// <summary>The single source id every recipe card declares.</summary>
    internal const string SourceId = "loader-log";

    /// <summary>An error-severity line was found in the newest loader log.</summary>
    internal const string ErrorCode = "recipe.loader-log-error";

    /// <summary>A warning-severity line was found in the newest loader log.</summary>
    internal const string WarningCode = "recipe.loader-log-warning";

    /// <summary>The loader is installed but has not written a log yet.</summary>
    internal const string MissingCode = "recipe.loader-log-missing";

    /// <summary>The newest loader log exists but could not be read.</summary>
    internal const string UnreadableCode = "recipe.loader-log-unreadable";

    /// <summary>The loaders this runtime supports but the pack did not install.</summary>
    internal const string NotInstalledCode = "recipe.loader-not-installed";

    private const int MaximumEvidence = 5;
    private const int MaximumExcerpt = 400;
    private const int MaximumTailLines = 5_000;
    private const long MaximumTailBytes = 4L * 1024 * 1024;

    /// <summary>The existing loader log files under one game directory, newest first. An absent or
    /// unknown game directory has no sources.</summary>
    internal static IReadOnlyList<DiagnosticSource> Sources(
        RecipeRuntime runtime,
        GamePack pack,
        string? gameDirectory)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(pack);
        if (NewestLog(runtime, pack, gameDirectory) is not { } path)
            return [];
        string root;
        try
        {
            root = Path.GetFullPath(gameDirectory!);
        }
        catch (Exception exception) when (exception is ArgumentException
            or NotSupportedException
            or PathTooLongException)
        {
            return [];
        }
        return
        [
            new DiagnosticSource(
                SourceId,
                DiagnosticSourceKinds.SessionLog,
                Path.GetFullPath(path),
                $"{runtime.LoaderLabel(pack)} log")
            {
                Root = root,
            },
        ];
    }

    /// <summary>Reads the newest declared loader log and returns stable findings. The read is
    /// bounded by the request and the tail policy, and every excerpt is redacted.</summary>
    internal static async Task<DiagnosticReport> DiagnoseAsync(
        RecipeRuntime runtime,
        GamePack pack,
        DiagnosticRequest request,
        string? gameDirectory,
        bool loaderInstalled,
        bool gameInstalled,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(pack);
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();
        var instanceId = RecipeContent.NormalizeInstanceId(request.InstanceId);
        var generated = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        var findings = new List<DiagnosticFinding>();
        var warnings = new List<string>();
        if (!RecipeContent.IsKnownInstance(runtime, pack, request.InstanceId))
            return new DiagnosticReport(pack.EcosystemId, instanceId, generated, findings, warnings);
        if (!string.IsNullOrWhiteSpace(request.SourceId)
            && !string.Equals(request.SourceId, SourceId, StringComparison.Ordinal))
        {
            throw new DiagnosticException(
                DiagnosticErrorCodes.NoSource,
                $"The pack declares one diagnostic source, '{SourceId}', not "
                + $"'{request.SourceId}'.");
        }

        var source = Sources(runtime, pack, gameDirectory).FirstOrDefault();
        if (!loaderInstalled)
        {
            var label = runtime.LoaderLabel(pack);
            findings.Add(new DiagnosticFinding(
                NotInstalledCode,
                gameInstalled ? DiagnosticSeverities.Warning : DiagnosticSeverities.Info,
                $"{label} is not installed",
                $"The loader log is unavailable until {label} is installed for "
                + $"'{pack.DisplayName}'.",
                Next: $"rl recipe loader install {pack.Id} --allow-network --allow-write"));
            return new DiagnosticReport(pack.EcosystemId, instanceId, generated, findings, warnings);
        }
        if (source is null)
        {
            findings.Add(new DiagnosticFinding(
                MissingCode,
                DiagnosticSeverities.Info,
                "The loader has not written a log yet",
                $"No declared {runtime.LoaderLabel(pack)} log exists under the game "
                + "directory. Start the game once, then diagnose again.",
                Next: $"rl recipe play {pack.Id} --allow-launch"));
            return new DiagnosticReport(pack.EcosystemId, instanceId, generated, findings, warnings);
        }

        var lines = Math.Clamp(request.TailLines, 1, MaximumTailLines);
        LogTail tail;
        try
        {
            tail = await LogTailReader.ReadAsync(
                    source.Path,
                    new LogTailOptions
                    {
                        Lines = lines,
                        MaxBytes = MaximumTailBytes,
                        MaxLineCharacters = 2_000,
                    },
                    ct)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is LogTailException
            or IOException
            or UnauthorizedAccessException)
        {
            findings.Add(new DiagnosticFinding(
                UnreadableCode,
                DiagnosticSeverities.Error,
                "The loader log could not be read",
                exception.Message,
                Confidence: 1));
            return new DiagnosticReport(
                pack.EcosystemId,
                instanceId,
                generated,
                findings,
                warnings)
            {
                Sources = [source],
            };
        }

        if (tail.Truncated)
            warnings.Add("Only the newest bounded window of the loader log was read.");
        var errors = new List<(LogRecord Record, int Line)>();
        var warningsFound = new List<(LogRecord Record, int Line)>();
        for (var index = 0; index < tail.Records.Count; index++)
        {
            var record = tail.Records[index];
            var level = Level(runtime, pack, record.Text);
            if (level >= LogLevel.Error)
                errors.Add((record, index + 1));
            else if (level == LogLevel.Warn)
                warningsFound.Add((record, index + 1));
        }
        if (errors.Count > 0)
        {
            findings.Add(Finding(
                ErrorCode,
                DiagnosticSeverities.Error,
                "The loader log contains errors",
                $"{errors.Count} error line(s) in the newest {tail.Records.Count} line(s) of "
                + $"{Path.GetFileName(source.Path)}.",
                errors));
        }
        if (warningsFound.Count > 0)
        {
            findings.Add(Finding(
                WarningCode,
                DiagnosticSeverities.Warning,
                "The loader log contains warnings",
                $"{warningsFound.Count} warning line(s) in the newest "
                + $"{tail.Records.Count} line(s) of {Path.GetFileName(source.Path)}.",
                warningsFound));
        }
        return new DiagnosticReport(
            pack.EcosystemId,
            instanceId,
            generated,
            findings,
            warnings)
        {
            Sources = [source],
        };
    }

    private static DiagnosticFinding Finding(
        string code,
        string severity,
        string title,
        string detail,
        IReadOnlyList<(LogRecord Record, int Line)> matches) =>
        new(code, severity, title, detail)
        {
            Evidence =
            [
                .. matches
                    .Take(MaximumEvidence)
                    .Select(match => new DiagnosticEvidence(
                        SourceId,
                        match.Line,
                        Excerpt(match.Record.Text))),
            ],
        };

    private static string Excerpt(string text)
    {
        var redacted = LogRedactor.Redact(text).Trim();
        return redacted.Length <= MaximumExcerpt ? redacted : redacted[..MaximumExcerpt];
    }

    /// <summary>A loader family may carry a level-prefix regex the shared parser cannot read; it
    /// is applied before the parser's neutral fallback.</summary>
    private static LogLevel Level(RecipeRuntime runtime, GamePack pack, string text)
    {
        var level = LogLevelParser.Detect(text);
        if (level != LogLevel.Unknown)
            return level;
        var pattern = runtime.LoaderFamily(pack)?.LogLevelPattern;
        if (string.IsNullOrWhiteSpace(pattern))
            return LogLevel.Unknown;
        var match = Regex.Match(
            text,
            pattern,
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (!match.Success)
            return LogLevel.Unknown;
        return match.Groups["level"].Value.ToUpperInvariant() switch
        {
            "FATAL" => LogLevel.Fatal,
            "ERROR" => LogLevel.Error,
            "WARN" or "WARNING" => LogLevel.Warn,
            "INFO" or "MESSAGE" => LogLevel.Info,
            "DEBUG" => LogLevel.Debug,
            _ => LogLevel.Unknown,
        };
    }

    private static string? NewestLog(
        RecipeRuntime runtime,
        GamePack pack,
        string? gameDirectory)
    {
        if (string.IsNullOrWhiteSpace(gameDirectory))
            return null;
        var family = runtime.LoaderFamily(pack);
        if (family is null)
            return null;
        string? newest = null;
        var newestAt = DateTime.MinValue;
        foreach (var relative in family.LogPaths)
        {
            string path;
            try
            {
                path = PathSafety.CombineWithin(gameDirectory, relative);
            }
            catch (Exception exception) when (exception is ArgumentException
                or PathSafetyException
                or IOException)
            {
                continue;
            }
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists)
                    continue;
                if (newest is null || info.LastWriteTimeUtc > newestAt)
                {
                    newest = path;
                    newestAt = info.LastWriteTimeUtc;
                }
            }
            catch (Exception exception) when (exception is IOException
                or UnauthorizedAccessException)
            {
                continue;
            }
        }
        return newest;
    }
}

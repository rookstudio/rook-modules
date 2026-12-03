using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Re.Module.Sdk;

namespace Re.Module.Library;

/// <summary>Plans and executes local installer recipes. The engine has no shell: every effect is
/// a typed step, every path is checked against the install root, downloads require a checksum and
/// progress is written to both the store and a journal before the next effect starts.</summary>
internal sealed class LibraryInstaller(
    LibraryRepository games,
    LibraryInstallRepository installs,
    ModuleOptions options)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    internal string DefaultRoot(string recipeId) =>
        Path.Combine(
            Path.GetFullPath(options.Setting("RL_LIBRARY_ROOT")
                ?? Path.Combine(Xdg("XDG_DATA_HOME", ".local/share"), "rook", "library")),
            recipeId);

    internal string ResolveRoot(LoadedInstallRecipe recipe, string? installDir) =>
        string.IsNullOrWhiteSpace(installDir)
            ? DefaultRoot(recipe.Recipe.Id)
            : Path.GetFullPath(LibraryText.ExpandPath(installDir));

    internal async Task<LibraryInstallPlan> PlanAsync(
        LoadedInstallRecipe loaded,
        string installDir,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var state = await installs.GetAsync(loaded.Recipe.Id, ct).ConfigureAwait(false);
        var stages = new List<InstallPlanStage>();
        var sources = new Dictionary<string, InstallSource>(StringComparer.Ordinal);
        long payload = 0;
        long network = 0;
        for (var stageIndex = 0; stageIndex < loaded.Recipe.Stages.Count; stageIndex++)
        {
            var stage = loaded.Recipe.Stages[stageIndex];
            long bytes = 0;
            foreach (var step in stage.Steps)
            {
                if (string.Equals(step.Type, "download", StringComparison.OrdinalIgnoreCase))
                {
                    bytes += step.Bytes ?? 0;
                    payload += step.Bytes ?? 0;
                    network += step.Bytes ?? 0;
                    var uri = new Uri(step.Url!, UriKind.Absolute);
                    var prefix = uri.IsFile ? Path.GetDirectoryName(uri.LocalPath) ?? "" : uri.Host;
                    sources.TryAdd(
                        "network:" + prefix,
                        new InstallSource("network", prefix, "download " + step.To));
                }
                else if (string.Equals(step.Type, "execute", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(step.Type, "wine", StringComparison.OrdinalIgnoreCase))
                {
                    sources.TryAdd(
                        "local:" + step.Program + step.Command,
                        new InstallSource(
                            "local",
                            step.Program ?? step.Command ?? "local",
                            "run " + (step.Program ?? step.Command)));
                }
            }

            stages.Add(new InstallPlanStage(
                stageIndex,
                stage.Name,
                stage.Steps.Count,
                bytes,
                stage.Irreversible,
                stage.Consent ?? stage.Name,
                []));
        }

        return new LibraryInstallPlan(
            loaded.Recipe.Id,
            loaded.Recipe.Name,
            installDir,
            stages.Count,
            payload,
            network,
            sources.Values.OrderBy(source => source.Kind, StringComparer.Ordinal)
                .ThenBy(source => source.Prefix, StringComparer.Ordinal)
                .ToArray(),
            stages,
            state is not null,
            state?.Status,
            loaded.Path);
    }

    internal async Task<LibraryInstallResult> RunAsync(
        LoadedInstallRecipe loaded,
        string installDir,
        CancellationToken ct)
    {
        var existing = await installs.GetAsync(loaded.Recipe.Id, ct).ConfigureAwait(false);
        if (existing is { Status: "succeeded" })
        {
            throw new InstallerException(
                InstallerErrors.AlreadyInstalled,
                $"Recipe '{loaded.Recipe.Id}' is already installed at {existing.InstallRoot}.");
        }

        if (existing is not null)
        {
            throw new InstallerException(
                InstallerErrors.StateExists,
                $"An installer record for '{loaded.Recipe.Id}' already exists in "
                + $"{existing.Status} state. Run 'rl library install repair {loaded.Recipe.Id}'.");
        }

        var root = Path.GetFullPath(installDir);
        EnsureRootOwned(root, null);
        return await ExecuteAsync(
            loaded, root, 0, 0, 0, null, false, ct).ConfigureAwait(false);
    }

    internal async Task<LibraryInstallResult> RepairAsync(
        LoadedInstallRecipe loaded,
        LibraryInstallState state,
        CancellationToken ct)
    {
        if (!state.RecipeHash.Equals(loaded.Hash, StringComparison.OrdinalIgnoreCase))
        {
            throw new InstallerException(
                InstallerErrors.RecipeChanged,
                "The recipe changed after the failed install; refusing to repair it.");
        }

        if (state.Status == "succeeded")
        {
            throw new InstallerException(
                InstallerErrors.AlreadyInstalled,
                $"Recipe '{state.RecipeId}' already completed.");
        }

        EnsureRootOwned(state.InstallRoot, state);
        return await ExecuteAsync(
            loaded,
            state.InstallRoot,
            state.StageIndex,
            state.StepIndex,
            state.StepsCompleted,
            state,
            true,
            ct).ConfigureAwait(false);
    }

    internal Task<LibraryInstallState?> StateAsync(string id, CancellationToken ct) =>
        installs.GetAsync(id, ct);

    private async Task<LibraryInstallResult> ExecuteAsync(
        LoadedInstallRecipe loaded,
        string root,
        int startStage,
        int startStep,
        int completedBefore,
        LibraryInstallState? existing,
        bool repair,
        CancellationToken ct)
    {
        var recipe = loaded.Recipe;
        var total = recipe.Stages.Sum(stage => stage.Steps.Count);
        var now = DateTimeOffset.UtcNow;
        var state = new LibraryInstallState(
            recipe.Id,
            recipe.Name,
            loaded.Path,
            loaded.Hash,
            root,
            "running",
            startStage,
            startStep,
            completedBefore,
            total,
            existing?.StartedAt ?? now,
            now,
            existing?.GameId,
            null);
        Directory.CreateDirectory(root);
        var artifacts = new Dictionary<string, string>(StringComparer.Ordinal);
        await SaveStateAsync(state, ct).ConfigureAwait(false);

        var completed = completedBefore;
        try
        {
            for (var stageIndex = startStage; stageIndex < recipe.Stages.Count; stageIndex++)
            {
                var stage = recipe.Stages[stageIndex];
                var firstStep = stageIndex == startStage ? startStep : 0;
                for (var stepIndex = firstStep; stepIndex < stage.Steps.Count; stepIndex++)
                {
                    state = state with
                    {
                        StageIndex = stageIndex,
                        StepIndex = stepIndex,
                        UpdatedAt = DateTimeOffset.UtcNow,
                        Status = "running",
                        Error = null,
                    };
                    await SaveStateAsync(state, ct).ConfigureAwait(false);
                    await ExecuteStepAsync(
                        recipe, stage.Steps[stepIndex], root, artifacts, ct).ConfigureAwait(false);
                    completed++;
                    var nextStep = stepIndex + 1;
                    var nextStage = stageIndex;
                    if (nextStep >= stage.Steps.Count)
                    {
                        nextStage = stageIndex + 1;
                        nextStep = 0;
                    }

                    state = state with
                    {
                        StageIndex = nextStage,
                        StepIndex = nextStep,
                        StepsCompleted = completed,
                        UpdatedAt = DateTimeOffset.UtcNow,
                    };
                    await SaveStateAsync(state, ct).ConfigureAwait(false);
                }
            }

            var gameId = await AddGameAsync(recipe, root, ct).ConfigureAwait(false);
            state = state with
            {
                Status = "succeeded",
                StageIndex = recipe.Stages.Count,
                StepIndex = 0,
                StepsCompleted = total,
                UpdatedAt = DateTimeOffset.UtcNow,
                GameId = gameId,
                Error = null,
            };
            await SaveStateAsync(state, CancellationToken.None).ConfigureAwait(false);
            return Result(
                loaded, state, true, false, "install", completed, total, gameId, null, null,
                repair ? "Repair completed." : null, null);
        }
        catch (OperationCanceledException)
        {
            state = state with
            {
                Status = "interrupted",
                UpdatedAt = DateTimeOffset.UtcNow,
                Error = "The installer was interrupted.",
            };
            await SaveStateAsync(state, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        catch (InstallerException exception)
        {
            state = state with
            {
                Status = "failed",
                UpdatedAt = DateTimeOffset.UtcNow,
                Error = exception.Message,
            };
            await SaveStateAsync(state, CancellationToken.None).ConfigureAwait(false);
            return Result(
                loaded, state, false, false, "install", completed, total, null,
                exception.Code, exception.Message, null, null);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            state = state with
            {
                Status = "failed",
                UpdatedAt = DateTimeOffset.UtcNow,
                Error = exception.Message,
            };
            await SaveStateAsync(state, CancellationToken.None).ConfigureAwait(false);
            return Result(
                loaded, state, false, false, "install", completed, total, null,
                InstallerErrors.StepFailed, exception.Message, null, null);
        }
    }

    private async Task ExecuteStepAsync(
        InstallRecipe recipe,
        InstallStep step,
        string root,
        IDictionary<string, string> artifacts,
        CancellationToken ct)
    {
        switch (step.Type.Trim().ToLowerInvariant())
        {
            case "download":
            {
                var algorithm = (step.HashAlgorithm ?? "sha256").Trim().ToLowerInvariant();
                string archive;
                try
                {
                    archive = await VerifiedArchive.DownloadAsync(
                        step.Url!,
                        Path.Combine(
                            Path.GetFullPath(options.Setting("RL_INSTALLER_CACHE")
                                ?? Path.Combine(
                                    Xdg("XDG_CACHE_HOME", ".cache"), "rook", "installers")),
                            recipe.Id),
                        step.Hash!.Trim().ToLowerInvariant(),
                        algorithm,
                        ct).ConfigureAwait(false);
                }
                catch (ArchiveFailure failure)
                {
                    throw new InstallerException(
                        failure.Code == ArchiveFailureCodes.ChecksumMismatch
                            ? InstallerErrors.ChecksumMismatch
                            : InstallerErrors.DownloadFailed,
                        failure.Message);
                }

                var key = step.To!.Replace('\\', '/');
                artifacts[key] = archive;
                artifacts[Path.GetFileName(key)] = archive;
                break;
            }
            case "extract":
            {
                var archive = Artifact(step.Archive!, artifacts);
                var destination = Resolve(root, step.To ?? ".");
                Directory.CreateDirectory(destination);
                try
                {
                    await ArchiveExtractor.ExtractAsync(archive, destination, ct)
                        .ConfigureAwait(false);
                }
                catch (ManagedRunnerException exception)
                {
                    throw new InstallerException(InstallerErrors.ArchiveInvalid, exception.Message);
                }
                catch (InvalidDataException exception)
                {
                    throw new InstallerException(InstallerErrors.ArchiveInvalid, exception.Message);
                }
                break;
            }
            case "copy":
                CopyPath(Source(step.From!, artifacts, root), Resolve(root, step.To!));
                break;
            case "move":
            {
                var source = Source(step.From!, artifacts, root);
                var destination = Resolve(root, step.To!);
                if (Directory.Exists(source))
                    Directory.Move(source, destination);
                else
                    File.Move(source, destination, overwrite: true);
                break;
            }
            case "chmodx":
                MakeExecutable(Resolve(root, step.Path!));
                break;
            case "write_file":
            {
                var path = Resolve(root, step.Path!);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await File.WriteAllTextAsync(path, step.Content!, ct).ConfigureAwait(false);
                break;
            }
            case "write_json":
            {
                var path = Resolve(root, step.Path!);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using var document = JsonDocument.Parse(step.Content!);
                await File.WriteAllTextAsync(
                    path,
                    JsonSerializer.Serialize(document.RootElement, Json),
                    ct).ConfigureAwait(false);
                break;
            }
            case "execute":
                await ExecuteAsync(step, root, ct).ConfigureAwait(false);
                break;
            case "wine":
                await WineAsync(recipe, step, root, ct).ConfigureAwait(false);
                break;
            default:
                throw new InstallerException(
                    InstallerErrors.RecipeInvalid, $"Unknown step type '{step.Type}'.");
        }
    }

    private async Task ExecuteAsync(InstallStep step, string root, CancellationToken ct)
    {
        var program = Resolve(root, step.Program!);
        if (!File.Exists(program))
            throw new InstallerException(
                InstallerErrors.ExecuteFailed, $"Executable not found: {program}");
        var start = new ProcessStartInfo(program)
        {
            UseShellExecute = false,
            WorkingDirectory = step.WorkDir is null ? Path.GetDirectoryName(program)! : Resolve(root, step.WorkDir),
        };
        foreach (var argument in step.Args ?? [])
            start.ArgumentList.Add(argument);
        foreach (var (key, value) in step.Environment ?? [])
            start.Environment[key] = value;
        using var process = Process.Start(start)
            ?? throw new InstallerException(
                InstallerErrors.ExecuteFailed, $"Could not start {program}.");
        try
        {
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            throw;
        }

        if (process.ExitCode != 0)
            throw new InstallerException(
                InstallerErrors.ExecuteFailed,
                $"{Path.GetFileName(program)} exited with code {process.ExitCode}.");
    }

    private async Task WineAsync(
        InstallRecipe recipe,
        InstallStep step,
        string root,
        CancellationToken ct)
    {
        var prefix = step.Prefix ?? recipe.Game?.Prefix;
        var program = recipe.Game?.Runner;
        if (string.IsNullOrWhiteSpace(program))
            program = "wine";
        var start = new ProcessStartInfo(program)
        {
            UseShellExecute = false,
        };
        start.ArgumentList.Add(step.Command!);
        foreach (var argument in step.Args ?? [])
            start.ArgumentList.Add(argument);
        if (!string.IsNullOrWhiteSpace(prefix))
        {
            var resolved = Resolve(root, prefix);
            Directory.CreateDirectory(resolved);
            start.Environment["WINEPREFIX"] = resolved;
        }

        if (recipe.Game?.WineArch is { } arch)
            start.Environment["WINEARCH"] = arch;
        foreach (var (key, value) in step.Environment ?? [])
            start.Environment[key] = value;
        using var process = Process.Start(start)
            ?? throw new InstallerException(
                InstallerErrors.WineFailed, $"Could not start {program}.");
        try
        {
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            throw;
        }

        if (process.ExitCode != 0)
            throw new InstallerException(
                InstallerErrors.WineFailed,
                $"{program} {step.Command} exited with code {process.ExitCode}.");
    }

    private async Task<string?> AddGameAsync(
        InstallRecipe recipe,
        string root,
        CancellationToken ct)
    {
        if (recipe.Game is not { Executable: { Length: > 0 } executable } spec)
            return null;

        var gameId = string.IsNullOrWhiteSpace(spec.Id) ? recipe.Id : spec.Id;
        var existing = await games.GetAsync(gameId, ct).ConfigureAwait(false);
        if (existing is not null)
            return gameId;

        var profile = new LocalLaunchProfile(
            "default",
            "Default",
            Resolve(root, executable),
            spec.Runner ?? (spec.Prefix is null ? "native" : "wine"),
            null,
            null,
            spec.Prefix is null ? null : Resolve(root, spec.Prefix),
            spec.Arguments,
            spec.Environment,
            IsDefault: true,
            RunnerKind: spec.RunnerKind ?? (spec.Prefix is null
                ? LibraryRunnerKinds.Native
                : LibraryRunnerKinds.Wine),
            WineArch: spec.WineArch,
            RunnerId: null);
        try
        {
            await games.TryAddAsync(new LocalGame(
                gameId,
                spec.Name ?? recipe.Name,
                Metadata: new LocalGameMetadata(Source: "installer", SourceId: recipe.Id),
                Profiles: [profile],
                AddedAt: DateTimeOffset.UtcNow), ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            throw new InstallerException(
                InstallerErrors.GameConflict,
                $"Install files completed, but the game entry could not be added: {exception.Message}");
        }

        return gameId;
    }

    private async Task SaveStateAsync(LibraryInstallState state, CancellationToken ct)
    {
        await installs.SaveAsync(state, ct).ConfigureAwait(false);
        var path = Path.Combine(state.InstallRoot, ".rook", "install.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".tmp-" + Guid.NewGuid().ToString("n");
        try
        {
            await File.WriteAllTextAsync(
                temporary, JsonSerializer.Serialize(state, Json), ct).ConfigureAwait(false);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }

    private static LibraryInstallResult Result(
        LoadedInstallRecipe loaded,
        LibraryInstallState state,
        bool accepted,
        bool preview,
        string action,
        int completed,
        int total,
        string? gameId,
        string? code,
        string? error,
        string? warning,
        string? next) =>
        new(
            accepted,
            preview,
            action,
            loaded.Recipe.Id,
            state.InstallRoot,
            state.Status,
            completed,
            total,
            gameId,
            code,
            error,
            warning,
            next);

    private static void EnsureRootOwned(string root, LibraryInstallState? state)
    {
        if (!Directory.Exists(root))
            return;
        var journal = Path.Combine(root, ".rook", "install.json");
        var entries = Directory.EnumerateFileSystemEntries(root)
            .Where(path => !path.Equals(Path.Combine(root, ".rook"), StringComparison.Ordinal))
            .ToArray();
        if (entries.Length > 0 && !File.Exists(journal)
            && (state is null || !state.InstallRoot.Equals(root, StringComparison.Ordinal)))
        {
            throw new InstallerException(
                InstallerErrors.RootNotOwned,
                $"Install directory is not empty and has no installer journal: {root}");
        }
    }

    private static string Artifact(string name, IDictionary<string, string> artifacts) =>
        artifacts.TryGetValue(name.Replace('\\', '/'), out var path) || artifacts.TryGetValue(name, out path)
            ? path
            : throw new InstallerException(
                InstallerErrors.ArchiveInvalid, $"The recipe has not downloaded '{name}'.");

    private static string Source(
        string value,
        IDictionary<string, string> artifacts,
        string root)
    {
        if (artifacts.TryGetValue(value.Replace('\\', '/'), out var path)
            || artifacts.TryGetValue(value, out path))
            return path;
        return Resolve(root, value);
    }

    internal static string Resolve(string root, string relative)
    {
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root))
            + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(root, relative));
        if (!full.Equals(Path.TrimEndingDirectorySeparator(fullRoot), StringComparison.Ordinal)
            && !full.StartsWith(fullRoot, StringComparison.Ordinal))
            throw new InstallerException(
                InstallerErrors.PathEscape, $"Path escapes the install root: {relative}");
        return full;
    }

    private static void CopyPath(string source, string destination)
    {
        if (File.Exists(source))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(source, destination, overwrite: true);
            return;
        }

        if (!Directory.Exists(source))
            throw new InstallerException(
                InstallerErrors.StepFailed, $"Copy source does not exist: {source}");
        CopyDirectory(source, destination);
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var directory in Directory.EnumerateDirectories(source))
        {
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                throw new InstallerException(
                    InstallerErrors.StepFailed, $"Refusing to copy symlink: {directory}");
            CopyDirectory(directory, Path.Combine(destination, Path.GetFileName(directory)));
        }

        foreach (var file in Directory.EnumerateFiles(source))
        {
            if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                throw new InstallerException(
                    InstallerErrors.StepFailed, $"Refusing to copy symlink: {file}");
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: true);
        }
    }

    private static void MakeExecutable(string path)
    {
        if (OperatingSystem.IsWindows())
            return;
        if (!File.Exists(path))
            throw new InstallerException(
                InstallerErrors.StepFailed, $"chmodx path does not exist: {path}");
        var mode = File.GetUnixFileMode(path);
        File.SetUnixFileMode(
            path,
            mode | UnixFileMode.UserExecute | UnixFileMode.GroupExecute
                | UnixFileMode.OtherExecute);
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (Exception exception) when (exception is
            InvalidOperationException or System.ComponentModel.Win32Exception
            or NotSupportedException or AggregateException)
        {
            // The wait observes the exit; no second effect is needed.
        }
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

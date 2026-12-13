using Re.GameKit;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Re.Module.Sdk;

namespace Re.Module.Library.Install;

/// <summary>Plans and executes local installer recipes. The engine has no shell: every effect is
/// a typed step, every path is checked against the install root, downloads require a checksum and
/// progress is written to both the store and a journal before the next effect starts.</summary>
internal sealed class LibraryInstaller(
    ILibraryRecipeAuthority games,
    LibraryInstallRepository installs,
    ModuleOptions options)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

    internal string DefaultRoot(string recipeId) =>
        Path.Combine(
            Path.GetFullPath(options.Setting("RL_LIBRARY_ROOT")
                ?? LibraryPaths.RookData("library")),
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

        await EnsureGameEntryAvailableAsync(loaded.Recipe, ct).ConfigureAwait(false);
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

        await EnsureGameEntryAvailableAsync(loaded.Recipe, ct).ConfigureAwait(false);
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

    internal async Task<LibraryInstallUninstallResult> UninstallAsync(
        LibraryInstallState state,
        bool apply,
        CancellationToken ct)
    {
        if (state.Status is not ("succeeded" or "failed" or "interrupted"))
        {
            throw new InstallerException(
                InstallerErrors.NotSucceeded,
                $"Recipe '{state.RecipeId}' is in '{state.Status}' state; wait for the running "
                + "install or repair it before uninstalling. A failed or interrupted install can "
                + "be uninstalled because only recorded owned paths are removed.");
        }

        var root = Path.GetFullPath(state.InstallRoot);
        var next = "rl library list";
        var messagingState = state;
        if (state.GameId is { Length: > 0 } gameId)
        {
            // A record written before this check could name a card that another recipe or the
            // person owns. Never suggest removing a library entry the install does not own.
            var game = await games.GetAsync(gameId, ct).ConfigureAwait(false);
            if (game is not null && IsRecipeOwned(game, state.RecipeId))
                next = $"rl library remove {gameId} --yes";
            else
                messagingState = state with { GameId = null };
        }

        using var lease = LibraryInstallLease.Acquire(root, ct);
        if (!Directory.Exists(root))
        {
            if (apply)
                await installs.DeleteAsync(state.RecipeId, ct).ConfigureAwait(false);
            return new LibraryInstallUninstallResult(
                true,
                !apply,
                state.RecipeId,
                root,
                apply ? "removed" : "planned",
                [],
                [],
                "The install root was already missing; only the install record remains.",
                next);
        }

        var manifest = InstallOwnershipTracker.Load(root)
            ?? throw new InstallerException(
                InstallerErrors.OwnershipMissing,
                $"No ownership manifest exists for '{state.RecipeId}' in {root}; refusing to "
                + "guess which files belong to the install.");
        if (!manifest.RecipeId.Equals(state.RecipeId, StringComparison.Ordinal)
            || !manifest.InstallRoot.Equals(root, PathComparison))
        {
            throw new InstallerException(
                InstallerErrors.OwnershipConflict,
                $"The ownership manifest does not belong to '{state.RecipeId}' at {root}.");
        }

        var result = LibraryInstallerMaintenance.Uninstall(messagingState, manifest, apply);
        if (apply && result.Status == "removed")
            await installs.DeleteAsync(state.RecipeId, ct).ConfigureAwait(false);
        return result;
    }

    internal Task<LibraryInstallVerification> VerifyAsync(
        LibraryInstallState state,
        CancellationToken ct)
    {
        var root = Path.GetFullPath(state.InstallRoot);
        var manifest = InstallOwnershipTracker.Load(root)
            ?? throw new InstallerException(
                InstallerErrors.OwnershipMissing,
                $"No ownership manifest exists for '{state.RecipeId}' in {root}.");
        if (!manifest.RecipeId.Equals(state.RecipeId, StringComparison.Ordinal)
            || !manifest.InstallRoot.Equals(root, PathComparison))
        {
            throw new InstallerException(
                InstallerErrors.OwnershipConflict,
                $"The ownership manifest does not belong to '{state.RecipeId}' at {root}.");
        }

        ct.ThrowIfCancellationRequested();
        return Task.FromResult(LibraryInstallerMaintenance.Verify(state, manifest));
    }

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
        var completed = completedBefore;
        // Validate and open the root before writing a running record. A root owned by another
        // recipe must refuse without leaving a poisoned state row for this recipe.
        using var lease = LibraryInstallLease.Acquire(root, ct);
        var ownership = await InstallOwnershipTracker
            .OpenAsync(root, recipe, ct).ConfigureAwait(false);
        try
        {
            await SaveStateAsync(state, ct).ConfigureAwait(false);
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
                    try
                    {
                        await ExecuteStepAsync(
                            recipe, stage.Steps[stepIndex], root, artifacts, ct)
                            .ConfigureAwait(false);
                        await ownership.AfterStepAsync(stage.Steps[stepIndex], true, ct)
                            .ConfigureAwait(false);
                    }
                    catch
                    {
                        // A failed/cancelled step can still leave partial outputs; claim them
                        // before the failure record is persisted so uninstall can clean them.
                        try
                        {
                            await ownership.AfterStepAsync(
                                stage.Steps[stepIndex],
                                false,
                                CancellationToken.None).ConfigureAwait(false);
                        }
                        catch (Exception captureException) when (captureException is not
                            OutOfMemoryException)
                        {
                            // Preserve the original failure; a lost claim is reported as
                            // unverifiable on the next manifest read.
                        }

                        throw;
                    }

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
        catch (PathSafetyException exception)
        {
            state = state with
            {
                Status = "failed",
                UpdatedAt = DateTimeOffset.UtcNow,
                Error = exception.Message,
            };
            try
            {
                await SaveStateAsync(state, CancellationToken.None).ConfigureAwait(false);
            }
            catch (PathSafetyException)
            {
                // The journal itself is behind a link; report the original refusal.
            }

            return Result(
                loaded, state, false, false, "install", completed, total, null,
                InstallerErrors.PathEscape, exception.Message, null, null);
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
                                ?? LibraryPaths.RookCache("installers")),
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
                var relative = RelativeDestination(root, destination);
                try
                {
                    await ArchiveExtractor.ExtractAsync(archive, root, relative, ct)
                        .ConfigureAwait(false);
                }
                catch (ArchiveFailure exception)
                {
                    throw new InstallerException(InstallerErrors.ArchiveInvalid, exception.Message);
                }
                break;
            }
            case "copy":
                await CopyPathAsync(
                    Source(step.From!, artifacts, root), Resolve(root, step.To!), root, ct)
                    .ConfigureAwait(false);
                break;
            case "move":
                await MovePathAsync(
                    Source(step.From!, artifacts, root), Resolve(root, step.To!), root, ct)
                    .ConfigureAwait(false);
                break;
            case "chmodx":
                MakeExecutable(Resolve(root, step.Path!));
                break;
            case "write_file":
                await WriteConfinedAsync(
                    root, Resolve(root, step.Path!), step.Content!, ct).ConfigureAwait(false);
                break;
            case "write_json":
            {
                using var document = JsonDocument.Parse(step.Content!);
                await WriteConfinedAsync(
                    root,
                    Resolve(root, step.Path!),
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
        ToolResult result;
        try
        {
            result = await new ToolRunner().RunAsync(
                new ToolRequest(
                    program,
                    step.Args ?? [],
                    step.WorkDir is null
                        ? Path.GetDirectoryName(program)!
                        : Resolve(root, step.WorkDir),
                    step.Environment,
                    KillTree: true),
                ct).ConfigureAwait(false);
        }
        catch (ToolException exception)
        {
            throw new InstallerException(InstallerErrors.ExecuteFailed, exception.Message);
        }
        if (result.ExitCode != 0)
            throw new InstallerException(
                InstallerErrors.ExecuteFailed,
                $"{Path.GetFileName(program)} exited with code {result.ExitCode}.");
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
        var arguments = new List<string> { step.Command! };
        arguments.AddRange(step.Args ?? []);
        var environment = new Dictionary<string, string>(
            step.Environment ?? new Dictionary<string, string>(),
            StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(prefix))
        {
            var resolved = Resolve(root, prefix);
            Directory.CreateDirectory(resolved);
            environment["WINEPREFIX"] = resolved;
        }
        if (recipe.Game?.WineArch is { } arch)
            environment["WINEARCH"] = arch;

        ToolResult result;
        try
        {
            result = await new ToolRunner().RunAsync(
                new ToolRequest(program, arguments, Environment: environment, KillTree: true),
                ct).ConfigureAwait(false);
        }
        catch (ToolException exception)
        {
            throw new InstallerException(InstallerErrors.WineFailed, exception.Message);
        }
        if (result.ExitCode != 0)
            throw new InstallerException(
                InstallerErrors.WineFailed,
                $"{program} {step.Command} exited with code {result.ExitCode}.");
    }

    /// <summary>Refuses a recipe whose game id is already a library entry this recipe did not
    /// create. The check runs before any stage, download or journal write, so a collision costs
    /// nothing; reinstall and repair of the recipe's own entry still pass.</summary>
    private async Task EnsureGameEntryAvailableAsync(InstallRecipe recipe, CancellationToken ct)
    {
        if (recipe.Game is not { Executable: { Length: > 0 } } spec)
            return;

        var gameId = string.IsNullOrWhiteSpace(spec.Id) ? recipe.Id : spec.Id;
        var existing = await games.GetAsync(gameId, ct).ConfigureAwait(false);
        if (existing is null || IsRecipeOwned(existing, recipe.Id))
            return;

        throw new InstallerException(
            InstallerErrors.GameConflict,
            GameConflictMessage(gameId, recipe.Id, existing)
            + " No install step ran. Rename the recipe's game.id, or remove that library entry "
            + "first.");
    }

    /// <summary>The convention <see cref="AddGameAsync"/> writes: a card it created records the
    /// installer as its source and the recipe id as the source identity.</summary>
    private static bool IsRecipeOwned(LocalGame game, string recipeId) =>
        string.Equals(game.Metadata?.Source, "installer", StringComparison.Ordinal)
        && string.Equals(game.Metadata?.SourceId, recipeId, StringComparison.Ordinal);

    private static string GameConflictMessage(string gameId, string recipeId, LocalGame? existing) =>
        $"The game entry '{gameId}'"
        + (existing is null ? " already exists." : $" already exists as '{existing.Name}'.")
        + $" It was not created by recipe '{recipeId}', so the installer refuses to bind or "
        + "replace it.";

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
        {
            if (IsRecipeOwned(existing, recipe.Id))
                return gameId;
            throw new InstallerException(
                InstallerErrors.GameConflict,
                GameConflictMessage(gameId, recipe.Id, existing)
                + " Install files were written; the existing entry was left untouched.");
        }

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
            var added = await games.AddAsync(new LocalGame(
                gameId,
                spec.Name ?? recipe.Name,
                Metadata: new LocalGameMetadata(Source: "installer", SourceId: recipe.Id),
                Profiles: [profile],
                AddedAt: DateTimeOffset.UtcNow), ct).ConfigureAwait(false);
            if (!added.Added)
            {
                if (added.Code == LocalGameErrors.Duplicate)
                {
                    var raced = await games.GetAsync(gameId, ct).ConfigureAwait(false);
                    if (raced is not null && IsRecipeOwned(raced, recipe.Id))
                        return gameId;
                    throw new InstallerException(
                        InstallerErrors.GameConflict,
                        GameConflictMessage(gameId, recipe.Id, raced)
                        + " Install files were written; the existing entry was left untouched.");
                }

                throw new InstallerException(
                    InstallerErrors.GameConflict,
                    added.Message ?? $"The game entry '{gameId}' could not be added.");
            }
        }
        catch (InstallerException)
        {
            throw;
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
        EnsureDirectory(state.InstallRoot, Path.GetDirectoryName(path)!);
        using var set = new ConfinedFileSet(state.InstallRoot);
        set.Write(
            RelativeTo(state.InstallRoot, path),
            Encoding.UTF8.GetBytes(JsonSerializer.Serialize(state, Json)));
        await set.CommitAsync(ct).ConfigureAwait(false);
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

    private static async Task CopyPathAsync(
        string source,
        string destination,
        string root,
        CancellationToken ct)
    {
        if (File.Exists(source))
        {
            await CopyFileConfinedAsync(source, destination, root, ct).ConfigureAwait(false);
            return;
        }

        if (!Directory.Exists(source))
            throw new InstallerException(
                InstallerErrors.StepFailed, $"Copy source does not exist: {source}");
        if (PathSafety.IsWithin(Path.GetFullPath(source), Path.GetFullPath(destination)))
            throw new InstallerException(
                InstallerErrors.StepFailed,
                $"Copy destination is inside the source: {destination}");
        using var set = new ConfinedFileSet(root);
        await CopyDirectoryAsync(source, destination, root, set, ct).ConfigureAwait(false);
        await set.CommitAsync(ct).ConfigureAwait(false);
    }

    private static async Task CopyFileConfinedAsync(
        string source,
        string destination,
        string root,
        CancellationToken ct)
    {
        EnsureDirectory(root, Path.GetDirectoryName(destination)!);
        using var set = new ConfinedFileSet(root);
        await using var input = File.OpenRead(source);
        await set.WriteAsync(
            RelativeTo(root, destination), input, UnixModeOf(source), ct).ConfigureAwait(false);
        await set.CommitAsync(ct).ConfigureAwait(false);
    }

    private static async Task CopyDirectoryAsync(
        string source,
        string destination,
        string root,
        ConfinedFileSet set,
        CancellationToken ct)
    {
        set.CreateDirectory(RelativeTo(root, destination));
        foreach (var directory in Directory.EnumerateDirectories(source))
        {
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                throw new InstallerException(
                    InstallerErrors.StepFailed, $"Refusing to copy symlink: {directory}");
            await CopyDirectoryAsync(
                directory, Path.Combine(destination, Path.GetFileName(directory)), root, set, ct)
                .ConfigureAwait(false);
        }

        foreach (var file in Directory.EnumerateFiles(source))
        {
            if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                throw new InstallerException(
                    InstallerErrors.StepFailed, $"Refusing to copy symlink: {file}");
            var target = Path.Combine(destination, Path.GetFileName(file));
            await using var input = File.OpenRead(file);
            await set.WriteAsync(
                RelativeTo(root, target), input, UnixModeOf(file), ct).ConfigureAwait(false);
        }
    }

    private static async Task MovePathAsync(
        string source,
        string destination,
        string root,
        CancellationToken ct)
    {
        if (PathEquals(source, destination))
            return;

        if (Directory.Exists(source))
        {
            if (IsLinked(source))
                throw new InstallerException(
                    InstallerErrors.StepFailed, $"Refusing to move symlink: {source}");
            if (Directory.Exists(destination) || File.Exists(destination))
                throw new InstallerException(
                    InstallerErrors.StepFailed,
                    $"Move destination already exists: {destination}");
            if (PathSafety.IsWithin(Path.GetFullPath(source), Path.GetFullPath(destination)))
                throw new InstallerException(
                    InstallerErrors.StepFailed,
                    $"Move destination is inside the source: {destination}");
            EnsureNoLinkedDestinationParent(root, Path.GetDirectoryName(destination)!);
            using var set = new ConfinedFileSet(root);
            await CopyDirectoryAsync(source, destination, root, set, ct).ConfigureAwait(false);
            await set.CommitAsync(ct).ConfigureAwait(false);
            DeleteTree(source);
            return;
        }

        EnsureDirectory(root, Path.GetDirectoryName(destination)!);
        using (var set = new ConfinedFileSet(root))
        {
            await using var input = File.OpenRead(source);
            await set.WriteAsync(
                RelativeTo(root, destination), input, UnixModeOf(source), ct).ConfigureAwait(false);
            await set.CommitAsync(ct).ConfigureAwait(false);
        }

        File.Delete(source);
    }

    private static async Task WriteConfinedAsync(
        string root,
        string destination,
        string content,
        CancellationToken ct,
        UnixFileMode? mode = null) =>
        await WriteConfinedAsync(
            root, destination, Encoding.UTF8.GetBytes(content), ct, mode).ConfigureAwait(false);

    private static async Task WriteConfinedAsync(
        string root,
        string destination,
        byte[] bytes,
        CancellationToken ct,
        UnixFileMode? mode = null)
    {
        EnsureDirectory(root, Path.GetDirectoryName(destination)!);
        using var set = new ConfinedFileSet(root);
        set.Write(RelativeTo(root, destination), bytes, mode);
        await set.CommitAsync(ct).ConfigureAwait(false);
    }

    private static bool PathEquals(string left, string right) =>
        string.Equals(
            Path.GetFullPath(left), Path.GetFullPath(right), PathComparison);

    private static string RelativeDestination(string root, string destination)
    {
        var rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var destinationFull =
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
        return string.Equals(rootFull, destinationFull, PathComparison)
            ? "."
            : RelativeTo(root, destination);
    }

    private static UnixFileMode? UnixModeOf(string path)
    {
        if (OperatingSystem.IsWindows())
            return null;
        try
        {
            return File.GetUnixFileMode(path) & (UnixFileMode)0x1FF;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static void DeleteTree(string directory)
    {
        foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
        {
            if (IsLinked(entry))
            {
                File.Delete(entry);
                continue;
            }

            if (Directory.Exists(entry))
                DeleteTree(entry);
            else
                File.Delete(entry);
        }

        Directory.Delete(directory);
    }

    private static string RelativeTo(string root, string path)
    {
        var relative = Path.GetRelativePath(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)),
            Path.GetFullPath(path));
        if (relative == "." || Path.IsPathRooted(relative)
            || relative == ".."
            || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new InstallerException(
                InstallerErrors.PathEscape, $"Path escapes the install root: {path}");
        }

        return relative.Replace('\\', '/');
    }

    internal static void EnsureDirectory(string root, string directory)
    {
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var full = Path.GetFullPath(directory);
        if (!PathSafety.IsWithin(fullRoot, full))
            throw new InstallerException(
                InstallerErrors.PathEscape, $"Path escapes the install root: {directory}");
        if (!Directory.Exists(fullRoot))
            Directory.CreateDirectory(fullRoot);
        var relative = Path.GetRelativePath(fullRoot, full);
        if (relative == ".")
            return;
        var current = fullRoot;
        foreach (var segment in relative.Split(
            Path.DirectorySeparatorChar,
            StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            if (Directory.Exists(current))
            {
                if (IsLinked(current))
                    throw new PathSafetyException(
                        $"Refusing to write through symbolic link: {current}");
                continue;
            }

            if (File.Exists(current))
                throw new InstallerException(
                    InstallerErrors.StepFailed, $"A file blocks the directory: {current}");
            Directory.CreateDirectory(current);
        }
    }

    internal static void EnsureNoLinkedDestinationParent(string root, string directory)
    {
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var full = Path.GetFullPath(directory);
        if (!PathSafety.IsWithin(fullRoot, full))
            throw new InstallerException(
                InstallerErrors.PathEscape, $"Path escapes the install root: {directory}");
        var relative = Path.GetRelativePath(fullRoot, full);
        if (relative == ".")
            return;
        var current = fullRoot;
        foreach (var segment in relative.Split(
            Path.DirectorySeparatorChar,
            StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            if (!Directory.Exists(current))
                return;
            if (IsLinked(current))
                throw new PathSafetyException(
                    $"Refusing to write through symbolic link: {current}");
        }
    }

    internal static bool IsLinked(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0
                || new DirectoryInfo(path).LinkTarget is not null;
        }
        catch (Exception exception) when (exception is FileNotFoundException
            or DirectoryNotFoundException)
        {
            try
            {
                return new FileInfo(path).LinkTarget is not null;
            }
            catch (Exception nested) when (nested is IOException
                or UnauthorizedAccessException)
            {
                return false;
            }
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
}

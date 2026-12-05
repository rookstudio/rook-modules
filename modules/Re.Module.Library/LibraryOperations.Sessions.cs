using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Re.Abi;
using Re.Application;
using Re.Application.Operations;
using Re.Module.Sdk;
using Re.Product;
using Re.Vocab.Core;

namespace Re.Module.Library;

internal sealed partial class LibraryOperations
{
    private async Task<ProductCommandResult> RunningAsync(CancellationToken ct) =>
        await SessionListAsync(true, null, ct).ConfigureAwait(false);

    private async Task<ProductCommandResult> SessionsAsync(
        LibrarySessionsInput input,
        CancellationToken ct) =>
        await SessionListAsync(false, input.Game, ct).ConfigureAwait(false);

    private async Task<ProductCommandResult> SessionListAsync(
        bool runningOnly,
        string? game,
        CancellationToken ct)
    {
        var all = await sessions.ReconcileAsync(ct).ConfigureAwait(false);
        var filtered = all
            .Where(session => !runningOnly
                || session.State is LocalSessionStates.Starting or LocalSessionStates.Running)
            .Where(session => string.IsNullOrWhiteSpace(game)
                || session.GameId.Equals(game.Trim(), StringComparison.Ordinal))
            .ToArray();
        var views = filtered.Select(session => new LibrarySessionView(
            session.Id,
            session.GameId,
            session.ProfileId,
            session.ProfileName,
            session.State,
            session.State is LocalSessionStates.Starting or LocalSessionStates.Running,
            session.ProcessId,
            session.StartedAt,
            session.EndedAt,
            session.ExitCode,
            session.PlaytimeSeconds,
            session.Command,
            session.Error)).ToArray();
        var fields = new List<ResultField>
        {
            new("Sessions", views.Length.ToString(CultureInfo.InvariantCulture)),
            new("Running", views.Count(view => view.Running)
                .ToString(CultureInfo.InvariantCulture)),
            new("Playtime", LibraryPresentation.Playtime(
                views.Sum(view => view.PlaytimeSeconds))),
        };
        if (views.Length == 0)
        {
            fields.Add(new ResultField(
                "Detail",
                runningOnly
                    ? "No supervised game session is running."
                    : "No supervised game session has been recorded."));
        }

        var rows = views.Select(view => new[]
        {
            ProductPresentation.Cell(view.State,
                view.Running ? Emphasis.Positive : Emphasis.Muted),
            ProductPresentation.Cell(view.GameId, Emphasis.Info),
            ProductPresentation.Cell(view.ProfileId, Emphasis.Muted),
            ProductPresentation.Cell(
                view.ProcessId?.ToString(CultureInfo.InvariantCulture) ?? "—",
                Emphasis.Muted),
            ProductPresentation.Cell(
                view.StartedAt.ToString("u", CultureInfo.InvariantCulture), Emphasis.Muted),
            ProductPresentation.Cell(
                view.PlaytimeSeconds.ToString(CultureInfo.InvariantCulture), Emphasis.Muted),
            ProductPresentation.Cell(view.Command ?? "—", Emphasis.Muted),
        }).ToArray();
        var view = new PresentationView(
        [
            new FieldsSection(
                fields.Select(field => PresentedField.Of(field.Label, field.Value)).ToArray())
            {
                Title = runningOnly ? "Running sessions" : "Session history",
            },
            new TableSection(
                ["State", "Game", "Profile", "Pid", "Started", "Seconds", "Command"], rows)
            {
                Title = runningOnly ? "Running" : "Sessions",
            },
        ]);
        return new RichProductResult(
            true, fields, view, new LibrarySessionList(views, runningOnly));
    }

    private async Task<ProductCommandResult> StopAsync(
        LibraryStopInput input,
        CancellationToken ct)
    {
        var id = input.Id.Trim();
        var game = await repository.GetAsync(id, ct).ConfigureAwait(false);
        if (game is null)
            return NotFound(id);

        var all = await sessions.ReconcileAsync(ct).ConfigureAwait(false);
        var running = all
            .Where(session => session.GameId.Equals(id, StringComparison.Ordinal))
            .Where(session => session.State is LocalSessionStates.Starting
                or LocalSessionStates.Running)
            .ToArray();
        LocalSession? selected = null;
        if (!string.IsNullOrWhiteSpace(input.Session))
        {
            selected = running.FirstOrDefault(session =>
                session.Id.Equals(input.Session.Trim(), StringComparison.Ordinal));
            if (selected is null)
            {
                return ProductCommandResult.Refusal(
                    LocalGameErrors.SessionNotFound,
                    $"No running supervised session '{input.Session}' for '{id}'.");
            }

            running = [selected];
        }

        if (running.Length == 0)
        {
            return ProductCommandResult.Refusal(
                LocalGameErrors.SessionNotRunning,
                $"No supervised session is running for '{id}'. Run 'rl library running'.");
        }

        var target = selected ?? running[0];
        var stopCommand = StopCommand(id, target.Id);
        if (!input.Yes)
        {
            var previewFields = new List<ResultField>
            {
                new("Action", "stop"),
                new("Game", game.Name),
                new("Sessions", running.Length.ToString(CultureInfo.InvariantCulture)),
                new("Session", target.Id),
                new("State", target.State),
                new("Consent", "Re-run with --yes to request cancellation through the daemon."),
                new("Next", stopCommand),
            };
            return new RichProductResult(
                true, previewFields, ProductPanel("Session stop preview", previewFields),
                new LibrarySessionActionResult(
                    false, true, "stop", target.Id, id, target.State,
                    "Cancellation is not requested yet.", null, stopCommand));
        }

        if (daemon is null || !await daemon.IsRunningAsync(ct).ConfigureAwait(false))
        {
            return ProductCommandResult.Refusal(
                LocalGameErrors.DaemonUnavailable,
                "The daemon is not running, so a supervised session cannot be cancelled. "
                + "Start it with 'rl daemon start'.");
        }

        var failures = new List<string>();
        var canceled = 0;
        foreach (var session in running)
        {
            if (await daemon.CancelAsync(session.Id, ct).ConfigureAwait(false))
            {
                canceled++;
                continue;
            }

            var current = await sessions.GetAsync(session.Id, ct).ConfigureAwait(false);
            if (current is not null && !LibrarySessionProcess.IsAlive(current))
            {
                await sessions.FinishAsync(current with
                {
                    State = LocalSessionStates.Abandoned,
                    EndedAt = DateTimeOffset.UtcNow,
                    Error = "The process was already gone when stop was requested.",
                }, ct).ConfigureAwait(false);
                canceled++;
                continue;
            }

            failures.Add(session.Id);
        }

        var fields = new List<ResultField>
        {
            new("Action", "stop"),
            new("Game", game.Name),
            new("Requested", running.Length.ToString(CultureInfo.InvariantCulture)),
            new("Cancelled", canceled.ToString(CultureInfo.InvariantCulture)),
            new("Next", "rl library running"),
        };
        if (failures.Count > 0)
            fields.Add(new ResultField("Failed", string.Join(", ", failures)));
        var accepted = failures.Count == 0;
        var payload = new LibrarySessionActionResult(
            accepted, false, "stop", target.Id, id, target.State,
            accepted
                ? "Cancellation was requested through the daemon."
                : "Some sessions could not be cancelled.",
            accepted ? null : LocalGameErrors.SessionNotRunning,
            "rl library running");
        return new RichProductResult(
            accepted, fields,
            ProductPanel(accepted ? "Session stop requested" : "Session stop incomplete", fields),
            payload);
    }

    private async Task<ProductCommandResult> PlayAsync(
        LibraryPlayInput input,
        CancellationToken ct)
    {
        var id = input.Id.Trim();
        var game = await repository.GetAsync(id, ct).ConfigureAwait(false);
        if (game is null)
            return NotFound(id);
        var profile = game.FindProfile(input.Profile);
        if (profile is null)
            return ProfileNotFound(input.Profile ?? "");

        if (input.Background && input.Untracked)
        {
            return ProductCommandResult.Refusal(
                LocalGameErrors.Invalid, "--background and --untracked cannot be combined.");
        }

        var readiness = LibraryRunner.Inspect(profile);
        if (!readiness.Ready)
        {
            return ProductCommandResult.Refusal(
                LibraryPresentation.MissingCode(readiness),
                readiness.Summary + " Run '" + LibraryPresentation.StatusCommand(game, profile)
                + "' for the recipe.");
        }

        IReadOnlyList<string> extra;
        try
        {
            extra = LibraryText.Split(input.Arguments);
        }
        catch (ArgumentException exception)
        {
            return ProductCommandResult.Refusal(LocalGameErrors.Invalid, exception.Message);
        }

        var spec = LibraryRunner.Build(profile, extra);
        var status = LibraryPresentation.StatusOf(game, profile);
        if (!input.AllowLaunch)
        {
            var previewFields = new List<ResultField>
            {
                new("Action", "play"),
                new("Profile", profile.Id),
                new("Command", spec.Display),
                new("Mode", input.Untracked ? "untracked one-shot" : "supervised daemon"),
                new("Consent", "Re-run with --allow-launch to start the process."),
                new("Next", LibraryPresentation.PlayCommand(game, profile)),
            };
            return new RichProductResult(
                true, previewFields, ProductPanel("Local launch preview", previewFields),
                new LocalGameActionResult(
                    false, true, "play", game.Id, profile.Id, null, spec.Display, null, null,
                    null, LibraryPresentation.PlayCommand(game, profile), status,
                    Supervised: !input.Untracked));
        }

        if (input.Untracked)
            return await LaunchUntrackedAsync(game, profile, spec, status, ct)
                .ConfigureAwait(false);
        return await LaunchSupervisedAsync(game, profile, spec, extra, input.Background, ct)
            .ConfigureAwait(false);
    }

    private async Task<ProductCommandResult> LaunchUntrackedAsync(
        LocalGame game,
        LocalLaunchProfile profile,
        LocalLaunchSpec spec,
        LocalGameStatus status,
        CancellationToken ct)
    {
        string? processId;
        try
        {
            using var process = Process.Start(LibraryRunner.StartInfo(spec));
            if (process is null)
            {
                return LaunchFailure(game.Id, profile, spec,
                    "The operating system did not start the process.");
            }

            processId = process.Id.ToString(CultureInfo.InvariantCulture);
        }
        catch (Exception exception) when (exception is
            System.ComponentModel.Win32Exception
            or InvalidOperationException
            or IOException)
        {
            return LaunchFailure(game.Id, profile, spec, exception.Message);
        }

        var launched = DateTimeOffset.UtcNow;
        var warning = await SaveLaunchAsync(game.Id, launched, ct).ConfigureAwait(false);
        warning = warning is null
            ? "Untracked one-shot: exit code and playtime are not supervised."
            : warning + " Untracked one-shot: exit code and playtime are not supervised.";
        var launchedGame = game with
        {
            LastLaunchedAt = launched,
            LaunchCount = game.LaunchCount + 1,
        };
        var launchedStatus = LibraryPresentation.StatusOf(launchedGame, profile);
        var resultFields = new List<ResultField>
        {
            new("Action", "play"),
            new("Profile", profile.Id),
            new("Process id", processId),
            new("Command", spec.Display),
            new("Mode", "untracked one-shot (--untracked)"),
            new("Tracking", "exit code and playtime are not supervised."),
            new("Next", LibraryPresentation.StatusCommand(launchedGame, profile)),
        };
        resultFields.Add(new ResultField("Warning", warning));
        return new RichProductResult(
            true,
            resultFields,
            ProductPanel("Local game started (untracked)", resultFields),
            new LocalGameActionResult(
                true, false, "play", game.Id, profile.Id, processId, spec.Display, null, null,
                warning, LibraryPresentation.StatusCommand(launchedGame, profile), launchedStatus,
                Supervised: false));
    }

    private async Task<ProductCommandResult> LaunchSupervisedAsync(
        LocalGame game,
        LocalLaunchProfile profile,
        LocalLaunchSpec spec,
        IReadOnlyList<string> extra,
        bool background,
        CancellationToken ct)
    {
        if (daemon is null || !await daemon.IsRunningAsync(ct).ConfigureAwait(false))
        {
            return ProductCommandResult.Refusal(
                LocalGameErrors.DaemonUnavailable,
                "A supervised launch needs the background daemon. Start it with 'rl daemon start', "
                + "or pass --untracked for an explicit one-shot launch.");
        }

        var target = game.DefaultProfile?.Id.Equals(profile.Id, StringComparison.Ordinal) == true
            ? game.Id
            : game.Id + "@" + profile.Id;
        var request = new DaemonRequest(
            DaemonProtocol.Submit,
            Kind: "library.play",
            Target: target,
            Argv: extra);
        string? operationId = null;
        OperationStatus? terminal = null;
        try
        {
            await foreach (var frame in daemon.SendAsync(request, ct).ConfigureAwait(false))
            {
                if (frame.Type == DaemonFrame.Error)
                {
                    return ProductCommandResult.Failure(
                        frame.Message ?? "The daemon refused the supervised launch.");
                }

                if (frame.Type == DaemonFrame.Ack)
                {
                    operationId = frame.OperationId;
                    if (background || options.MachineReadable)
                        break;
                    continue;
                }

                if (frame.Progress is { } progress)
                {
                    terminal = progress.Status;
                    if (!background && !options.MachineReadable)
                        options.Progress?.Report(progress);
                }
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return ProductCommandResult.Refusal(
                LocalGameErrors.SessionUntracked,
                "The daemon connection ended before the supervised session was confirmed: "
                + exception.Message);
        }

        if (operationId is null)
            return ProductCommandResult.Failure("The daemon did not acknowledge the launch.");

        var session = await sessions.GetAsync(operationId!, ct).ConfigureAwait(false);
        var refreshed = await repository.GetAsync(game.Id, ct).ConfigureAwait(false) ?? game;
        var refreshedProfile = refreshed.FindProfile(profile.Id) ?? profile;
        var refreshedStatus = LibraryPresentation.StatusOf(refreshed, refreshedProfile);
        var finished = session?.EndedAt is not null;
        var failed = terminal is OperationStatus.Failed or OperationStatus.Canceled
            || session?.State is LocalSessionStates.Failed or LocalSessionStates.Stopped;
        var next = finished
            ? LibraryPresentation.StatusCommand(refreshed, refreshedProfile)
            : $"rl attach {operationId}";
        var fields = new List<ResultField>
        {
            new("Action", "play"),
            new("Profile", profile.Id),
            new("Operation", operationId!),
            new("Mode", background ? "supervised (background)" : "supervised"),
            new("Command", spec.Display),
        };
        if (session?.ProcessId is { } pid)
            fields.Add(new ResultField("Process id", pid.ToString(CultureInfo.InvariantCulture)));
        fields.Add(new ResultField(
            "State",
            session?.State ?? (background ? "submitted" : terminal?.ToString() ?? "submitted")));
        if (session?.ExitCode is { } exitCode)
            fields.Add(new ResultField("Exit code", exitCode.ToString(CultureInfo.InvariantCulture)));
        if (session?.PlaytimeSeconds is > 0)
            fields.Add(new ResultField("Playtime",
                LibraryPresentation.Playtime(session.PlaytimeSeconds)));
        if (failed && session?.Error is { } error)
            fields.Add(new ResultField("Error", error));
        fields.Add(new ResultField("Next", next));
        return new RichProductResult(
            !failed,
            fields,
            ProductPanel(failed ? "Supervised launch failed" : "Local game supervised", fields),
            new LocalGameActionResult(
                !failed, false, "play", game.Id, profile.Id,
                session?.ProcessId?.ToString(CultureInfo.InvariantCulture), spec.Display,
                failed ? LocalGameErrors.SessionUntracked : null,
                failed ? session?.Error : null, null, next, refreshedStatus,
                operationId, session?.ExitCode, true));
    }

    private async Task<ProductCommandResult> RemoveAsync(
        LibraryRemoveInput input,
        CancellationToken ct)
    {
        var id = input.Id.Trim();
        if (!input.Yes)
        {
            return ProductCommandResult.Refusal(
                LocalGameErrors.RemoveConfirmation,
                $"Re-run with --yes to delete the local recipe '{id}'. Game files are untouched.");
        }

        if (!await repository.DeleteAsync(id, ct).ConfigureAwait(false))
            return NotFound(id);
        var fields = new List<ResultField>
        {
            new("Action", "remove"),
            new("Id", id),
            new("Files", "the game directory and its files were not touched."),
            new("Next", "rl library list"),
        };
        return new RichProductResult(
            true, fields, ProductPanel("Local recipe removed", fields),
            new LocalGameActionResult(
                true, false, "remove", id, null, null, null, null, null, null,
                "rl library list", null));
    }

    private static ProductCommandResult StatusResult(
        LocalGame game,
        LocalLaunchProfile? profile)
    {
        var status = LibraryPresentation.StatusOf(game, profile);
        return new FetchProductResult(
            true,
            LibraryPresentation.StatusFields(status),
            LibraryPresentation.StatusView(status),
            status);
    }

    private static ProductCommandResult LaunchFailure(
        string id,
        LocalLaunchProfile profile,
        LocalLaunchSpec spec,
        string error)
    {
        var fields = new List<ResultField>
        {
            new("Action", "play"),
            new("Profile", profile.Id),
            new("Command", spec.Display),
            new("Error code", LocalGameErrors.LaunchFailed),
            new("Error", error),
        };
        return new RichProductResult(
            false, fields, ProductPanel("Local launch refused", fields),
            new LocalGameActionResult(
                false, false, "play", id, profile.Id, null, spec.Display,
                LocalGameErrors.LaunchFailed, error, null, null, null));
    }

    private static ProductCommandResult NotFound(string id) =>
        ProductCommandResult.Refusal(
            LocalGameErrors.NotFound,
            $"No local game has id '{id}'. Run 'rl library list'.");

    private static ProductCommandResult ProfileNotFound(string id) =>
        ProductCommandResult.Refusal(
            LocalGameErrors.ProfileNotFound,
            $"No launch profile has id '{id}'.");

    private static ProductCommandResult InvalidId() =>
        ProductCommandResult.Refusal(
            LocalGameErrors.IdInvalid,
            "Use an id of 1-64 characters: ASCII letters, digits, '.', '_' or '-'.");

    private static ProductCommandResult InvalidProfileId() =>
        ProductCommandResult.Refusal(
            LocalGameErrors.ProfileInvalid,
            "Use a profile id of 1-64 characters: ASCII letters, digits, '.', '_' or '-'.");

    private async Task<string?> SaveLaunchAsync(
        string id,
        DateTimeOffset launched,
        CancellationToken ct)
    {
        try
        {
            var updated = await repository.UpdateAsync(
                id,
                game => game with
                {
                    LastLaunchedAt = launched,
                    LaunchCount = game.LaunchCount + 1,
                },
                ct).ConfigureAwait(false);
            return updated is null
                ? "The recipe was removed while the game was starting; launch state was not saved."
                : null;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The game is already running; a bookkeeping failure is a warning, not a refusal.
            return $"Launch state was not saved: {exception.Message}";
        }
    }

    private static bool Matches(LocalGame game, LibraryListInput input)
    {
        if (input.Hidden)
        {
            if (!game.Hidden)
                return false;
        }
        else if (!input.IncludeHidden && game.Hidden)
        {
            return false;
        }

        if (input.Favorite && !game.Favorite)
            return false;
        var metadata = game.MetadataOrEmpty;
        if (input.Category is { Length: > 0 } category
            && !Contains(game.Categories, category))
            return false;
        if (input.Tag is { Length: > 0 } tag && !Contains(game.Tags, tag))
            return false;
        if (input.Genre is { Length: > 0 } genre && !Contains(metadata.Genres, genre))
            return false;
        if (input.Platform is { Length: > 0 } platform
            && !EqualsText(metadata.Platform, platform))
            return false;
        if (input.Runner is { Length: > 0 } runner
            && !EqualsText(
                LibraryPresentation.DisplayRunner(game.DefaultProfile?.Runner), runner))
            return false;
        if (input.RunnerKind is { Length: > 0 } kind)
        {
            var profile = game.DefaultProfile;
            if (profile is null || !EqualsText(LibraryRunner.Kind(profile), kind))
                return false;
        }
        if (input.Query is { Length: > 0 } query)
        {
            var haystack = string.Join(
                '\n',
                new[]
                {
                    game.Id, game.Name, game.SortName, metadata.Description,
                    metadata.Developer, metadata.Publisher, game.Notes,
                }.Concat(game.Categories ?? []).Concat(game.Tags ?? []));
            if (!haystack.Contains(query, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        return true;
    }

    private static IEnumerable<LocalGame> Sort(
        IEnumerable<LocalGame> games,
        string? sort,
        bool descending)
    {
        var key = string.IsNullOrWhiteSpace(sort) ? "name" : sort.Trim().ToLowerInvariant();
        IOrderedEnumerable<LocalGame> ordered = key switch
        {
            "name" => games
                .OrderBy(game => game.SortKey, StringComparer.OrdinalIgnoreCase)
                .ThenBy(game => game.Name, StringComparer.OrdinalIgnoreCase),
            "added" => games
                .OrderBy(game => game.AddedAt ?? DateTimeOffset.MinValue)
                .ThenBy(game => game.Name, StringComparer.OrdinalIgnoreCase),
            "last-played" => games
                .OrderBy(game => game.LastLaunchedAt ?? DateTimeOffset.MinValue)
                .ThenBy(game => game.Name, StringComparer.OrdinalIgnoreCase),
            "playtime" => games
                .OrderBy(game => game.PlaytimeSeconds)
                .ThenBy(game => game.Name, StringComparer.OrdinalIgnoreCase),
            "year" => games
                .OrderBy(game => game.MetadataOrEmpty.Year ?? int.MinValue)
                .ThenBy(game => game.Name, StringComparer.OrdinalIgnoreCase),
            _ => throw new ArgumentException(
                "Unknown sort. Use name, added, last-played, playtime or year."),
        };
        return descending ? ordered.Reverse() : ordered;
    }

    private async Task<(ManagedRunner? Runner, ProductCommandResult? Error)>
        ResolveManagedRunnerAsync(string? runnerId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(runnerId))
            return (null, null);
        var managed = await managedRunners.GetAsync(runnerId.Trim(), ct).ConfigureAwait(false);
        return managed is null
            ? (null, ProductCommandResult.Refusal(
                ManagedRunnerErrors.NotFound,
                $"No managed runner has id '{runnerId.Trim()}'. Run 'rl library runner list'."))
            : (managed, null);
    }

    private static bool TryProfile(
        string id,
        string name,
        string executable,
        string? runner,
        string? runnerArguments,
        string? workingDirectory,
        string? prefix,
        string? arguments,
        string? environment,
        string? runnerKind,
        string? wineArch,
        string? dllOverrides,
        string? wrappers,
        string? runnerId,
        bool isDefault,
        out LocalLaunchProfile profile,
        out string error)
    {
        profile = null!;
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(executable))
        {
            error = "An executable is required.";
            return false;
        }

        var program = LibraryText.NormalizeProgram(executable);
        if (program.Length == 0)
        {
            error = "An executable is required.";
            return false;
        }

        var profileName = string.IsNullOrWhiteSpace(name) ? "Default" : name.Trim();
        if (profileName.Length == 0)
        {
            error = "A profile name is required.";
            return false;
        }

        var kind = LibraryRunnerKinds.Infer(runner, runnerKind);
        if (!LibraryRunnerKinds.IsKnown(kind))
        {
            error = "Runner kind must be native, wine, proton, emulator or custom.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(runner)
            && kind is LibraryRunnerKinds.Emulator or LibraryRunnerKinds.Custom)
        {
            error = "A runner is required for the emulator and custom kinds.";
            return false;
        }

        if (!string.IsNullOrWhiteSpace(wineArch))
        {
            if (!IsWineArch(wineArch))
            {
                error = "Wine architecture must be win64 or win32.";
                return false;
            }

            if (kind != LibraryRunnerKinds.Wine)
            {
                error = "Wine architecture only applies to a wine profile.";
                return false;
            }
        }

        IReadOnlyDictionary<string, string> assignments;
        IReadOnlyDictionary<string, string> overrides;
        try
        {
            assignments = LibraryText.EnvironmentAssignments(environment);
            overrides = LibraryText.EnvironmentAssignments(dllOverrides);
        }
        catch (ArgumentException exception)
        {
            error = exception.Message;
            return false;
        }

        var wrapperList = LibraryText.List(wrappers);
        if (wrapperList.Any(string.IsNullOrWhiteSpace))
        {
            error = "Wrapper commands cannot be blank.";
            return false;
        }

        var effectiveArguments = Optional(runnerArguments);
        if (kind == LibraryRunnerKinds.Proton && effectiveArguments is null)
            effectiveArguments = "run";

        var normalizedRunner = NormalizeRunner(runner);
        if (string.IsNullOrWhiteSpace(runner)
            && kind is LibraryRunnerKinds.Wine or LibraryRunnerKinds.Proton)
        {
            normalizedRunner = kind == LibraryRunnerKinds.Wine ? "wine" : "proton";
        }

        profile = new LocalLaunchProfile(
            id,
            profileName,
            program,
            normalizedRunner,
            effectiveArguments,
            DirectoryPath(workingDirectory),
            DirectoryPath(prefix),
            Optional(arguments),
            assignments.Count == 0 ? null : assignments,
            isDefault,
            kind,
            kind == LibraryRunnerKinds.Wine ? Optional(wineArch) ?? "win64" : null,
            overrides.Count == 0 ? null : overrides,
            wrapperList.Count == 0 ? null : wrapperList,
            runnerId);
        return true;
    }

    private static bool TryYear(int? year, out string error)
    {
        error = string.Empty;
        if (year is null)
            return true;
        if (year is < 1 or > 9999)
        {
            error = "--year must be between 1 and 9999.";
            return false;
        }

        return true;
    }

    private static HashSet<string> ParseClear(string? value)
    {
        var clear = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(value))
            return clear;
        foreach (var field in value.Split(
            ',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (field is not ("sort-name" or "year" or "developer" or "publisher"
                or "platform" or "genre" or "description" or "categories" or "tags"
                or "notes" or "logo" or "cover" or "banner" or "hero" or "icon"
                or "wine-arch" or "dll-override" or "wrapper" or "runner-id"
                or "runner-args" or "workdir" or "prefix" or "args" or "env"))
            {
                throw new ArgumentException(
                    $"Unknown clear field '{field}'. Use sort-name, year, developer, publisher, "
                    + "platform, genre, description, categories, tags, notes, logo, cover, banner, "
                    + "hero, icon, wine-arch, dll-override, wrapper, runner-id, runner-args, "
                    + "workdir, prefix, args or env.",
                    nameof(value));
            }

            clear.Add(field);
        }

        return clear;
    }

    private static HashSet<string> ParseProfileClear(string? value)
    {
        var clear = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(value))
            return clear;
        foreach (var field in value.Split(
            ',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (field is not ("wine-arch" or "dll-override" or "wrapper" or "runner-id"
                or "runner-args" or "workdir" or "prefix" or "args" or "env"))
            {
                throw new ArgumentException(
                    $"Unknown profile clear field '{field}'. Use wine-arch, dll-override, wrapper, "
                    + "runner-id, runner-args, workdir, prefix, args or env.",
                    nameof(value));
            }

            clear.Add(field);
        }

        return clear;
    }

    private static bool Conflicts(LibrarySetInput input, HashSet<string> clear)
    {
        return clear.Contains("sort-name") && input.SortName is not null
            || clear.Contains("year") && input.Year is not null
            || clear.Contains("developer") && input.Developer is not null
            || clear.Contains("publisher") && input.Publisher is not null
            || clear.Contains("platform") && input.Platform is not null
            || clear.Contains("genre") && input.Genres is not null
            || clear.Contains("description") && input.Description is not null
            || clear.Contains("categories") && input.Categories is not null
            || clear.Contains("tags") && input.Tags is not null
            || clear.Contains("notes") && input.Notes is not null
            || clear.Contains("logo") && input.Logo is not null
            || clear.Contains("cover") && input.Cover is not null
            || clear.Contains("banner") && input.Banner is not null
            || clear.Contains("hero") && input.Hero is not null
            || clear.Contains("icon") && input.Icon is not null
            || clear.Contains("wine-arch") && input.WineArch is not null
            || clear.Contains("dll-override") && input.DllOverrides is not null
            || clear.Contains("wrapper") && input.Wrappers is not null
            || clear.Contains("runner-id") && input.RunnerId is not null
            || clear.Contains("runner-args") && input.RunnerArguments is not null
            || clear.Contains("workdir") && input.WorkingDirectory is not null
            || clear.Contains("prefix") && input.Prefix is not null
            || clear.Contains("args") && input.Arguments is not null
            || clear.Contains("env") && input.Environment is not null;
    }

    private static bool ProfileConflicts(
        LibraryProfileSetInput input,
        HashSet<string> clear)
    {
        return clear.Contains("wine-arch") && input.WineArch is not null
            || clear.Contains("dll-override") && input.DllOverrides is not null
            || clear.Contains("wrapper") && input.Wrappers is not null
            || clear.Contains("runner-id") && input.RunnerId is not null
            || clear.Contains("runner-args") && input.RunnerArguments is not null
            || clear.Contains("workdir") && input.WorkingDirectory is not null
            || clear.Contains("prefix") && input.Prefix is not null
            || clear.Contains("args") && input.Arguments is not null
            || clear.Contains("env") && input.Environment is not null;
    }

}

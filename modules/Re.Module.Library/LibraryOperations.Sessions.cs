using System.Globalization;
using Re.Application.Launching;
using Re.Kernel.Contracts;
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
        if (playStats is null)
        {
            return ProductCommandResult.Refusal(
                LibraryErrors.SessionUntracked,
                "This host does not provide the platform play-time ledger.");
        }

        IReadOnlyList<PlaySession> sessions;
        var gameId = string.IsNullOrWhiteSpace(game)
            ? null
            : (await catalog.FindAsync(game.Trim(), ct).ConfigureAwait(false))?.GameId
                ?? game.Trim();
        if (runningOnly)
        {
            sessions = await playStats.RunningAsync(ct).ConfigureAwait(false);
        }
        else
        {
            var query = new PlaySessionQuery(GameId: gameId, Limit: 100);
            sessions = (await playStats.SessionsAsync(query, ct).ConfigureAwait(false)).Sessions;
        }

        var filtered = sessions
            .Where(session => gameId is null || MatchesGame(session.GameId, gameId))
            .ToArray();
        var views = filtered.Select(session => new LibrarySessionView(
            session.SessionId,
            session.GameId,
            session.InstanceId ?? "",
            session.InstanceName ?? "",
            session.State,
            session.Running,
            session.ProcessId,
            session.StartedAt,
            session.EndedAt,
            session.ExitCode,
            session.DurationSeconds,
            null,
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
                    ? "No game session is running."
                    : "No game session has been recorded."));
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
        if (playStats is null)
        {
            return ProductCommandResult.Refusal(
                LibraryErrors.SessionUntracked,
                "This host does not provide the platform play-time ledger.");
        }

        var id = input.Id.Trim();
        var running = (await playStats.RunningAsync(ct).ConfigureAwait(false))
            .Where(session => MatchesGame(session.GameId, id))
            .ToArray();
        PlaySession? target;
        if (!string.IsNullOrWhiteSpace(input.Session))
        {
            target = running.FirstOrDefault(session =>
                session.SessionId.Equals(input.Session.Trim(), StringComparison.Ordinal));
            if (target is null)
            {
                return ProductCommandResult.Refusal(
                    LibraryErrors.SessionNotFound,
                    $"No running session '{input.Session}' for '{id}'.");
            }
        }
        else
        {
            target = running.FirstOrDefault();
        }

        if (target is null)
        {
            return ProductCommandResult.Refusal(
                LibraryErrors.SessionNotRunning,
                $"No session is running for '{id}'. Run 'rl library running'.");
        }

        var managed = FindManaged(target);
        if (managed is null)
        {
            return ProductCommandResult.Refusal(
                LibraryErrors.SessionUntracked,
                "This session is not owned by a durable managed process. A supervised launch "
                + "exits with the command that started it; stop it from that terminal.");
        }

        var next = "rl library running";
        if (!input.Yes)
        {
            var previewFields = new List<ResultField>
            {
                new("Action", "stop"),
                new("Game", target.GameId),
                new("Session", target.SessionId),
                new("Process id", managed.ProcessId?.ToString(CultureInfo.InvariantCulture)
                    ?? "—"),
                new("Consent", "Re-run with --yes to terminate the process tree."),
                new("Next", next),
            };
            return new RichProductResult(
                true,
                previewFields,
                LibraryPresentation.ProductPanel("Session stop preview", previewFields),
                new LibrarySessionActionResult(
                    false, true, "stop", target.SessionId, target.GameId, target.State,
                    "Re-run with --yes to terminate the process tree.", null, next));
        }

        try
        {
            await managedProcesses!.StopAsync(managed.SessionId, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return ProductCommandResult.Refusal(
                LibraryErrors.SessionUntracked,
                "The platform could not stop the managed process: " + exception.Message);
        }

        var fields = new List<ResultField>
        {
            new("Action", "stop"),
            new("Game", target.GameId),
            new("Session", target.SessionId),
            new("State", "stopped"),
            new("Next", next),
        };
        return new RichProductResult(
            true,
            fields,
            LibraryPresentation.ProductPanel("Session stop requested", fields),
            new LibrarySessionActionResult(
                true, false, "stop", target.SessionId, target.GameId, "stopped", null, null,
                next));
    }

    private ManagedProcessStatus? FindManaged(PlaySession session)
    {
        if (managedProcesses is null)
            return null;
        if (managedProcesses.Find(session.SessionId) is { } exact)
            return exact;
        return session.ProcessId is { } pid
            ? managedProcesses.List().FirstOrDefault(status =>
                status.Running && status.ProcessId == pid)
            : null;
    }

    private async Task<ProductCommandResult> PlayAsync(
        LibraryPlayInput input,
        CancellationToken ct)
    {
        var entry = await catalog.FindAsync(input.Id.Trim(), ct).ConfigureAwait(false);
        if (entry is null)
        {
            return ProductCommandResult.Refusal(
                LibraryErrors.NotFound,
                $"No library entry matches '{input.Id}'. Run 'rl library list'.");
        }

        if (entry.Stale)
        {
            return ProductCommandResult.Refusal(
                LibraryErrors.LaunchFailed,
                $"The live status of '{entry.Name}' is unavailable; the library is showing the "
                + "last known state. Run 'rl library list' when the source responds, then try "
                + "again.");
        }

        if (!string.IsNullOrWhiteSpace(input.Arguments))
        {
            return ProductCommandResult.Refusal(
                LibraryErrors.Invalid,
                "Per-launch arguments are not supported by the unified play command; edit the "
                + "recipe profile with 'rl library profile set'.");
        }

        var requestedProfile = string.IsNullOrWhiteSpace(input.Profile)
            ? null
            : input.Profile.Trim();
        var selectedTarget = requestedProfile is null
            ? entry.Targets.FirstOrDefault(target =>
                target.Id.Equals(entry.SelectedTargetId, StringComparison.Ordinal))
            : entry.Targets.FirstOrDefault(target =>
                target.Id.Equals(requestedProfile, StringComparison.Ordinal));
        if (requestedProfile is not null && selectedTarget is null)
        {
            return ProductCommandResult.Refusal(
                LocalGameErrors.ProfileNotFound,
                $"No launch profile has id '{requestedProfile}'.");
        }

        var facts = selectedTarget?.Facts ?? entry.Facts;
        var kind = facts.GetValueOrDefault("launch.kind");
        var launchSubject = facts.GetValueOrDefault("launch.subject") ?? selectedTarget?.Id;
        if (string.IsNullOrWhiteSpace(kind) || string.IsNullOrWhiteSpace(launchSubject)
            || facts.ContainsKey("launch.session") || facts.ContainsKey("launch.prepare"))
            return GamePlayRedirect(entry);

        if (selectedTarget is { Installed: false })
        {
            var code = selectedTarget.Facts.TryGetValue("readiness.code", out var targetCode)
                && targetCode.Length > 0
                ? targetCode
                : entry.Facts.TryGetValue("readiness.code", out var readinessCode)
                    && readinessCode.Length > 0
                    ? readinessCode
                    : LibraryErrors.LaunchFailed;
            return ProductCommandResult.Refusal(
                code,
                (selectedTarget.Detail ?? entry.Summary)
                + (entry.Next is { Length: > 0 } nextHint ? " Next: " + nextHint : ""));
        }

        if (selectedTarget is null && !entry.Ready)
        {
            var code = entry.Facts.TryGetValue("readiness.code", out var readinessCode)
                && readinessCode.Length > 0
                ? readinessCode
                : LibraryErrors.LaunchFailed;
            return ProductCommandResult.Refusal(
                code,
                entry.Summary + (entry.Next is { Length: > 0 } nextHint
                    ? " Next: " + nextHint
                    : ""));
        }

        if (launchWorkflow is null)
        {
            return ProductCommandResult.Refusal(
                LibraryErrors.LaunchFailed,
                "This host does not provide the platform launch workflow.");
        }

        var select = selectedTarget is { Active: false } && facts.GetValueOrDefault("launch.select") == "true";
        var deploy = selectedTarget is not null && facts.GetValueOrDefault("launch.deploy") == "true";
        var detach = input.Background || input.Untracked;
        var command = $"rl library play {entry.Id}"
            + (requestedProfile is null ? "" : $" --target {requestedProfile}")
            + (detach ? " --background" : "")
            + (select || deploy ? " --allow-write" : "") + " --allow-launch";
        if (selectedTarget is not null && (select || deploy))
        {
            if (!input.AllowLaunch || !input.AllowWrite)
            {
                var preparation = select && deploy ? "Select profile and apply content"
                    : select ? "Select profile" : "Apply content";
                ResultField[] preparationFields =
                [
                    new("Profile", selectedTarget.Name), new("Before launch", preparation),
                    new("Next", command),
                ];
                return new RichProductResult(true, preparationFields,
                    LibraryPresentation.ProductPanel("Launch preview", preparationFields),
                    new LibraryLaunchResult(false, true, "play", entry.Id, selectedTarget.Id, null,
                        null, null, null, null, command, entry, Supervised: !detach));
            }

            var deployment = deploy && games is not null
                ? (await games.ListAsync(ct).ConfigureAwait(false))
                    .FirstOrDefault(game => game.Id == entry.GameId) as IContentDeployment
                : null;
            if (deploy && deployment?.GameId != entry.GameId)
                return ProductCommandResult.Refusal(LibraryErrors.LaunchFailed, "Game content deployment is unavailable.");
            if (select)
            {
                var active = targets is null ? null
                    : await targets.SelectAsync(entry.GameId, selectedTarget.Id, ct).ConfigureAwait(false);
                if (active is not { Active: true } || active.Id != selectedTarget.Id || active.GameId != entry.GameId)
                    return ProductCommandResult.Refusal(LibraryErrors.LaunchFailed, "The game could not select this profile.");
            }
            if (deployment is not null)
            {
                var plan = await deployment.PlanAsync(selectedTarget.Id, ct: ct).ConfigureAwait(false);
                if (!plan.CanApply || string.IsNullOrWhiteSpace(plan.PlanHash))
                    return ProductCommandResult.Refusal(LibraryErrors.LaunchFailed,
                        plan.Warnings.FirstOrDefault() ?? "Resolve content conflicts before launching.");
                var applied = await deployment.ApplyAsync(new ContentDeploymentRequest(selectedTarget.Id,
                    Confirmed: true, Method: plan.Method, ExpectedPlanHash: plan.PlanHash), ct: ct).ConfigureAwait(false);
                if (!applied.Applied)
                    return ProductCommandResult.Refusal(LibraryErrors.LaunchFailed, "Could not apply the selected content.");
            }
        }
        var result = await launchWorkflow.LaunchAsync(
            new ApplicationLaunchRequest(
                new LaunchTarget(launchSubject, kind),
                Identity: facts.GetValueOrDefault("launch.identity") is { Length: > 0 } identity
                    ? LaunchIdentity.Named(identity) : null,
                Offline: facts.GetValueOrDefault("launch.offline") == "true",
                AllowLaunch: input.AllowLaunch,
                Detach: detach),
            ct).ConfigureAwait(false);

        if (result.Refusal is { } refusal)
        {
            return ProductCommandResult.Refusal(
                refusal.Code,
                refusal.Message + (refusal.Next is { Length: > 0 } nextText
                    ? " " + nextText
                    : ""));
        }

        if (!result.Approved)
        {
            var previewFields = new List<ResultField>
            {
                new("Action", "play"),
                new("Profile", input.Profile ?? ""),
                new("Mode", detach ? "background (detached)" : "supervised"),
                new("Consent", result.Consent),
                new("Next", command),
            };
            if (result.Caveat is { Length: > 0 } caveat)
                previewFields.Add(new ResultField("Caveat", caveat));
            return new RichProductResult(
                true, previewFields, LibraryPresentation.ProductPanel("Launch preview", previewFields),
                new LibraryLaunchResult(
                    false, true, "play", entry.Id, input.Profile, null, null, null, null,
                    null, command, entry,
                    Supervised: !detach));
        }

        var session = playStats is null
            ? null
            : detach
                ? await playStats.CurrentAsync(entry.GameId, ct).ConfigureAwait(false)
                : (await playStats.SessionsAsync(
                    new PlaySessionQuery(GameId: entry.GameId, Limit: 1), ct)
                    .ConfigureAwait(false)).Sessions.FirstOrDefault();
        var accepted = result.Started && (result.Successful || detach);
        var processId = session?.ProcessId?.ToString(CultureInfo.InvariantCulture);
        var next = detach
            ? $"rl library sessions --game {entry.Id}"
            : $"rl library show {entry.Id}";
        var refreshed = await catalog.FindAsync(entry.GameId, ct).ConfigureAwait(false) ?? entry;
        var fields = new List<ResultField>
        {
            new("Action", "play"),
            new("Game", entry.Name),
            new("Mode", detach ? "background (detached)" : "supervised"),
            new("State", accepted ? detach ? "started" : "exited" : "failed"),
        };
        if (processId is not null)
            fields.Add(new ResultField("Process id", processId));
        if (session?.SessionId is { Length: > 0 } sessionId)
            fields.Add(new ResultField("Session", sessionId));
        if (session?.ExitCode is { } exitCode)
            fields.Add(new ResultField("Exit code", exitCode.ToString(CultureInfo.InvariantCulture)));
        if (session?.DurationSeconds is > 0)
            fields.Add(new ResultField("Playtime", LibraryPresentation.Playtime(
                session.DurationSeconds)));
        if (result.Caveat is { Length: > 0 } resultCaveat)
            fields.Add(new ResultField("Caveat", resultCaveat));
        if (result.Error is { Length: > 0 } error)
            fields.Add(new ResultField("Error", error));
        fields.Add(new ResultField("Next", next));
        return new RichProductResult(
            accepted,
            fields,
            LibraryPresentation.ProductPanel(accepted ? "Game started" : "Launch failed", fields),
            new LibraryLaunchResult(
                accepted, false, "play", entry.Id, input.Profile, processId, null,
                accepted ? null : LibraryErrors.LaunchFailed, result.Error, result.Caveat,
                next, refreshed, session?.SessionId, session?.ExitCode ?? result.ExitCode,
                !detach))
        {
            Error = accepted
                ? null
                : new ProductError(
                    LibraryErrors.LaunchFailed,
                    result.Error ?? "The game process did not start."),
        };
    }

    private static ProductCommandResult GamePlayRedirect(LibraryEntryView entry)
    {
        if (string.IsNullOrWhiteSpace(entry.Next))
        {
            return ProductCommandResult.Refusal(
                LibraryErrors.LaunchFailed,
                $"'{entry.Name}' does not publish a launch command. Install or configure it in "
                + "its own module first.");
        }

        var fields = new List<ResultField>
        {
            new("Action", "play"),
            new("Game", entry.Name),
            new("Source", entry.Source),
            new("Next", entry.Next),
        };
        return new RichProductResult(
            true,
            fields,
            LibraryPresentation.ProductPanel("Play with the game module", fields),
            new LibraryLaunchResult(
                true,
                false,
                "play",
                entry.Id,
                null,
                null,
                null,
                null,
                null,
                null,
                entry.Next,
                entry,
                Entry: entry));
    }

    private static bool MatchesGame(string sessionGameId, string? game)
    {
        if (string.IsNullOrWhiteSpace(game))
            return true;
        var value = game.Trim();
        return sessionGameId.Equals(value, StringComparison.Ordinal)
            || sessionGameId.Equals(
                value.StartsWith("library:", StringComparison.Ordinal)
                    ? value
                    : "library:" + value,
                StringComparison.Ordinal);
    }
}

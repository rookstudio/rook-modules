using System.Diagnostics;
using Re.Application;
using Re.Application.Operations;
using Re.Platform;
using Re.Product;

namespace Re.Module.Library;

/// <summary>Resolves and runs a supervised local game inside the background daemon. With a
/// host-provided process-session seam the game is a durable session: the operation returns once
/// the process starts, and the record, play tracker and process ledger own the rest of its life.
/// An older host without the seam keeps the direct, in-operation process tree as a fallback.</summary>
internal sealed class LibrarySessionSupervisor(
    LibraryRepository repository,
    LibrarySessionRepository sessions,
    IProcessSessions? processSessions = null,
    IPlayTracker? playTracker = null)
{
    internal async Task<SubmitResolution> ResolveAsync(
        DaemonRequest request,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Target))
            return SubmitResolution.Refuse("a library play submit needs a game target");

        var (gameId, profileId) = ParseTarget(request.Target);
        var game = await repository.GetAsync(gameId, ct).ConfigureAwait(false);
        if (game is null)
            return SubmitResolution.Refuse($"no local game '{gameId}'");
        var profile = game.FindProfile(profileId);
        if (profile is null)
            return SubmitResolution.Refuse($"no profile '{profileId ?? "default"}' on '{gameId}'");

        var readiness = LibraryRunner.Inspect(profile);
        if (!readiness.Ready)
            return SubmitResolution.Refuse(readiness.Summary);

        var extra = request.Argv ?? [];
        var spec = LibraryRunner.Build(profile, extra);
        var operationId = $"library:play:{game.Id}:{Guid.NewGuid():N}";
        var title = "Play " + game.Name;
        return SubmitResolution.Accept(new SubmitSpec(
            operationId,
            title,
            (progress, token) => RunAsync(
                operationId, game.Id, game.Name, profile, spec, progress, token)));
    }

    private Task<OperationTerminal> RunAsync(
        string operationId,
        string gameId,
        string gameName,
        LocalLaunchProfile profile,
        LocalLaunchSpec spec,
        IProgress<OperationProgress> progress,
        CancellationToken ct) =>
        processSessions is null
            ? RunDirectAsync(operationId, gameId, gameName, profile, spec, progress, ct)
            : RunDetachedAsync(operationId, gameId, gameName, profile, spec, progress, ct);

    private async Task<OperationTerminal> RunDetachedAsync(
        string operationId,
        string gameId,
        string gameName,
        LocalLaunchProfile profile,
        LocalLaunchSpec spec,
        IProgress<OperationProgress> progress,
        CancellationToken ct)
    {
        var startedAt = DateTimeOffset.UtcNow;
        var session = NewSession(operationId, gameId, profile, spec, startedAt);
        if (!await sessions.TryBeginAsync(session, ct).ConfigureAwait(false))
            return AlreadyRunning(gameId);

        IProcessSession process;
        try
        {
            process = await processSessions!
                .StartAsync(ProcessSpec(spec), ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return await FinishAsync(
                session, LocalSessionStates.Stopped, null, "Stopped by request.",
                startedAt, started: false, play: null, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return await FinishAsync(
                session, LocalSessionStates.Failed, null, exception.Message,
                startedAt, started: false, play: null, CancellationToken.None)
                .ConfigureAwait(false);
        }

        if (process.ProcessId is not { } pid)
        {
            var outcome = await process.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            return await FinishAsync(
                session,
                LocalSessionStates.Failed,
                outcome.ExitCode,
                outcome.Error ?? "The operating system did not start the game process.",
                startedAt,
                started: false,
                play: null,
                CancellationToken.None).ConfigureAwait(false);
        }

        var processStartedAt = TryStartTime(pid);
        var (_, _, warning) = await MarkRunningAsync(
            session, gameName, pid, process.Id, processStartedAt, startedAt, progress)
            .ConfigureAwait(false);
        return new OperationTerminal(
            OperationStatus.Succeeded, DescribeRunning(pid, warning));
    }

    private async Task<OperationTerminal> RunDirectAsync(
        string operationId,
        string gameId,
        string gameName,
        LocalLaunchProfile profile,
        LocalLaunchSpec spec,
        IProgress<OperationProgress> progress,
        CancellationToken ct)
    {
        var startedAt = DateTimeOffset.UtcNow;
        var session = NewSession(operationId, gameId, profile, spec, startedAt);
        if (!await sessions.TryBeginAsync(session, ct).ConfigureAwait(false))
            return AlreadyRunning(gameId);

        Process? process = null;
        var started = false;
        int? exitCode = null;
        string? error = null;
        var state = LocalSessionStates.Failed;
        PlaySession? play = null;
        try
        {
            process = Process.Start(LibraryRunner.StartInfo(spec));
            if (process is null)
            {
                error = "The operating system did not start the game process.";
                return await FinishAsync(
                    session, state, exitCode, error, startedAt, started, play, ct)
                    .ConfigureAwait(false);
            }

            started = true;
            var processStartedAt = TryStartTime(process.Id);
            (session, play, _) = await MarkRunningAsync(
                session,
                gameName,
                process.Id,
                processSessionId: null,
                processStartedAt,
                startedAt,
                progress).ConfigureAwait(false);

            try
            {
                await process.WaitForExitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                state = LocalSessionStates.Stopped;
                error = "Stopped by request.";
                TryKill(process);
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            }

            exitCode = process.ExitCode;
            if (state != LocalSessionStates.Stopped)
            {
                state = exitCode == 0 ? LocalSessionStates.Exited : LocalSessionStates.Failed;
                if (exitCode != 0)
                    error = $"The game exited with code {exitCode}.";
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            state = LocalSessionStates.Failed;
            error = exception.Message;
            if (process is not null)
                TryKill(process);
        }
        catch (OperationCanceledException)
        {
            state = LocalSessionStates.Stopped;
            error = "Stopped by request.";
            if (process is not null)
                TryKill(process);
        }
        finally
        {
            process?.Dispose();
        }

        return await FinishAsync(
            session, state, exitCode, error, startedAt, started, play, CancellationToken.None)
            .ConfigureAwait(false);
    }

    private async Task<(LocalSession Session, PlaySession? Play, string? Warning)> MarkRunningAsync(
        LocalSession session,
        string gameName,
        int processId,
        string? processSessionId,
        DateTimeOffset? processStartedAt,
        DateTimeOffset startedAt,
        IProgress<OperationProgress> progress)
    {
        var running = session with
        {
            State = LocalSessionStates.Running,
            ProcessId = processId,
            ProcessStartedAt = processStartedAt,
            ProcessSessionId = processSessionId,
        };
        // The process exists now; durable tracking must not lose it because the operation's token
        // was cancelled at the same moment.
        await sessions
            .UpdateAsync(session.Id, _ => running, CancellationToken.None)
            .ConfigureAwait(false);
        var play = await BeginPlayAsync(
            session.Id,
            session.GameId,
            gameName,
            session.ProfileId,
            session.ProfileName,
            processId,
            processStartedAt,
            startedAt,
            CancellationToken.None).ConfigureAwait(false);
        var warning = await SaveLaunchStartAsync(session.GameId, startedAt, CancellationToken.None)
            .ConfigureAwait(false);

        progress.Report(new OperationProgress(
            session.Id,
            OperationStatus.Running,
            "running",
            "Playing " + session.ProfileName,
            0,
            0,
            0,
            0,
            0,
            $"pid {processId}",
            warning));
        return (running, play, warning);
    }

    private async Task<PlaySession?> BeginPlayAsync(
        string operationId,
        string gameId,
        string gameName,
        string profileId,
        string profileName,
        int processId,
        DateTimeOffset? processStartedAt,
        DateTimeOffset startedAt,
        CancellationToken ct)
    {
        if (playTracker is null)
            return null;
        try
        {
            return await playTracker.BeginAsync(
                new PlaySessionStart(
                    "library:" + gameId,
                    gameName,
                    SessionId: operationId,
                    InstanceId: profileId,
                    InstanceName: profileName,
                    Source: PlaySessionSources.Library,
                    Tracking: PlayTrackingModes.Detached,
                    ProcessId: processId,
                    ProcessStartedAt: processStartedAt,
                    StartedAt: startedAt),
                ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // A play-time write never gates a launch the person already approved.
            return null;
        }
    }

    private async Task<OperationTerminal> FinishAsync(
        LocalSession session,
        string state,
        int? exitCode,
        string? error,
        DateTimeOffset startedAt,
        bool started,
        PlaySession? play,
        CancellationToken ct)
    {
        var endedAt = DateTimeOffset.UtcNow;
        var playtime = (long)Math.Max(0, (endedAt - startedAt).TotalSeconds);
        var final = session with
        {
            State = state,
            EndedAt = endedAt,
            ExitCode = exitCode,
            PlaytimeSeconds = playtime,
            Error = error,
        };
        var transitioned = await sessions.FinishAsync(final, ct).ConfigureAwait(false) is not null;
        if (transitioned && play is not null)
        {
            try
            {
                await playTracker!.FinishAsync(
                    play.SessionId,
                    new PlaySessionFinish(
                        state switch
                        {
                            LocalSessionStates.Exited => PlaySessionStates.Exited,
                            LocalSessionStates.Stopped => PlaySessionStates.Stopped,
                            _ => PlaySessionStates.Failed,
                        },
                        EndedAt: endedAt,
                        Duration: TimeSpan.FromSeconds(playtime),
                        ExitCode: exitCode,
                        Error: error,
                        Started: started,
                        Successful: state == LocalSessionStates.Exited),
                    ct).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                error = error is null ? exception.Message : error + "; " + exception.Message;
            }
        }

        if (transitioned && started)
        {
            try
            {
                await repository.UpdateAsync(
                    session.GameId,
                    game => game with
                    {
                        PlaytimeSeconds = game.PlaytimeSeconds + playtime,
                    },
                    ct).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // The process outcome is authoritative; a later status can repair the aggregate.
                error = error is null ? exception.Message : error + "; " + exception.Message;
            }
        }

        var status = state switch
        {
            LocalSessionStates.Exited => OperationStatus.Succeeded,
            LocalSessionStates.Stopped => OperationStatus.Canceled,
            _ => OperationStatus.Failed,
        };
        return new OperationTerminal(status, error ?? $"Exit code {exitCode}.");
    }

    private async Task<string?> SaveLaunchStartAsync(
        string gameId,
        DateTimeOffset startedAt,
        CancellationToken ct)
    {
        try
        {
            var updated = await repository.UpdateAsync(
                gameId,
                game => game with
                {
                    LastLaunchedAt = startedAt,
                    LaunchCount = game.LaunchCount + 1,
                },
                ct).ConfigureAwait(false);
            return updated is null ? "The launch counter was not updated." : null;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return "The launch counter was not updated: " + exception.Message;
        }
    }

    private static LocalSession NewSession(
        string operationId,
        string gameId,
        LocalLaunchProfile profile,
        LocalLaunchSpec spec,
        DateTimeOffset startedAt) =>
        new(
            operationId,
            gameId,
            profile.Id,
            profile.Name,
            spec.Display,
            LocalSessionStates.Starting,
            null,
            null,
            startedAt,
            null,
            null,
            0,
            null);

    private static ProcessSessionSpec ProcessSpec(LocalLaunchSpec spec) =>
        new(
            spec.Program,
            spec.Arguments,
            string.IsNullOrWhiteSpace(spec.WorkingDirectory)
                ? Environment.CurrentDirectory
                : spec.WorkingDirectory,
            spec.Environment);

    private static OperationTerminal AlreadyRunning(string gameId) =>
        new(OperationStatus.Failed, $"A launch is already running for '{gameId}'.");

    private static string DescribeRunning(int pid, string? warning) =>
        warning is null
            ? $"The game is running (pid {pid})."
            : $"The game is running (pid {pid}). {warning}";

    private static DateTimeOffset? TryStartTime(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return process.StartTime.ToUniversalTime();
        }
        catch (Exception exception) when (exception is
            ArgumentException or InvalidOperationException
            or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return null;
        }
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
            // The wait observes the exit; a raced or partially killed tree needs no second effect.
        }
    }

    private static (string GameId, string? ProfileId) ParseTarget(string target)
    {
        var value = target.Trim();
        var at = value.IndexOf('@', StringComparison.Ordinal);
        return at <= 0
            ? (value, null)
            : (value[..at], value[(at + 1)..]);
    }
}

using System.Diagnostics;
using Re.Application;
using Re.Application.Operations;
using Re.Product;

namespace Re.Module.Library;

/// <summary>Resolves and runs a supervised local game inside the background daemon. The operation
/// owns the process tree, turns cancellation into a stop, records exit and playtime, and releases
/// the per-game launch lock in every terminal path.</summary>
internal sealed class LibrarySessionSupervisor(
    LibraryRepository repository,
    LibrarySessionRepository sessions,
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

    private async Task<OperationTerminal> RunAsync(
        string operationId,
        string gameId,
        string gameName,
        LocalLaunchProfile profile,
        LocalLaunchSpec spec,
        IProgress<OperationProgress> progress,
        CancellationToken ct)
    {
        var startedAt = DateTimeOffset.UtcNow;
        var session = new LocalSession(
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
        if (!await sessions.TryBeginAsync(session, ct).ConfigureAwait(false))
        {
            return new OperationTerminal(
                OperationStatus.Failed,
                $"A launch is already running for '{gameId}'.");
        }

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
            var processStartedAt = TryStartTime(process);
            session = session with
            {
                State = LocalSessionStates.Running,
                ProcessId = process.Id,
                ProcessStartedAt = processStartedAt,
            };
            await sessions.UpdateAsync(operationId, _ => session, ct).ConfigureAwait(false);
            play = await BeginPlayAsync(
                operationId, gameId, gameName, profile, process, processStartedAt, startedAt, ct)
                .ConfigureAwait(false);
            var launchWarning = await SaveLaunchStartAsync(
                gameId, startedAt, ct).ConfigureAwait(false);

            progress.Report(new OperationProgress(
                operationId,
                OperationStatus.Running,
                "running",
                "Playing " + profile.Name,
                0,
                0,
                0,
                0,
                0,
                $"pid {process.Id}",
                launchWarning));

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

    private async Task<PlaySession?> BeginPlayAsync(
        string operationId,
        string gameId,
        string gameName,
        LocalLaunchProfile profile,
        Process process,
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
                    InstanceId: profile.Id,
                    InstanceName: profile.Name,
                    Source: PlaySessionSources.Library,
                    Tracking: PlayTrackingModes.Supervised,
                    ProcessId: process.Id,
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
        await sessions.FinishAsync(final, ct).ConfigureAwait(false);
        if (play is not null)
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

        if (started)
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

    private static DateTimeOffset? TryStartTime(Process process)
    {
        try
        {
            return process.StartTime.ToUniversalTime();
        }
        catch (Exception exception) when (exception is
            InvalidOperationException or System.ComponentModel.Win32Exception
            or NotSupportedException)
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

using System.Diagnostics;
using Re.Abi;
using Re.Platform;
using Re.Product;

namespace Re.Module.Library;

/// <summary>The launch lock is separate from the session so a second process cannot pass the
/// running check before the first session is visible. The lock names the session that owns it.</summary>
internal sealed record LibraryLaunchLock(
    string GameId,
    string ProfileId,
    string SessionId,
    DateTimeOffset StartedAt);

/// <summary>Durable supervised-session state and the per-game launch lock. Writes are gated in this
/// process and use the store's atomic compare-and-write when it is available.</summary>
internal sealed class LibrarySessionRepository(
    IStore store,
    IProcessSessions? processSessions = null,
    IPlayTracker? playTracker = null,
    LibraryRepository? games = null)
{
    internal const string SessionKind = "library.session";
    internal const string LockKind = "library.launch-lock";
    private const int RetainedSessions = 64;
    private static readonly TimeSpan StartingGrace = TimeSpan.FromSeconds(30);

    private readonly IStoreAtomic? _atomic = store as IStoreAtomic;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<IReadOnlyList<LocalSession>> ListAsync(CancellationToken ct = default)
    {
        var sessions = new List<LocalSession>();
        await foreach (var (entity, session) in store.QueryAsync<LocalSession>(ct)
            .ConfigureAwait(false))
        {
            if (entity.Kind == SessionKind)
                sessions.Add(session);
        }

        return sessions
            .OrderByDescending(session => session.StartedAt)
            .ThenBy(session => session.Id, StringComparer.Ordinal)
            .ToArray();
    }

    public Task<LocalSession?> GetAsync(string id, CancellationToken ct = default) =>
        store.GetAsync<LocalSession>(Entity(SessionKind, id), ct);

    /// <summary>Creates the session only when no live launch owns the game's lock.</summary>
    public async Task<bool> TryBeginAsync(LocalSession session, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (!await TryAcquireLockAsync(session, ct).ConfigureAwait(false))
            return false;
        try
        {
            await store.SetAsync(Entity(SessionKind, session.Id), session, ct).ConfigureAwait(false);
            return true;
        }
        catch
        {
            await ReleaseLockAsync(session.GameId, session.Id, ct).ConfigureAwait(false);
            throw;
        }
    }

    public async Task<LocalSession?> UpdateAsync(
        string id,
        Func<LocalSession, LocalSession> update,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        if (_atomic is not null)
        {
            LocalSession? next = null;
            var result = await _atomic.UpdateAsync<LocalSession>(
                Entity(SessionKind, id),
                current => next = update(current),
                ct).ConfigureAwait(false);
            return result.Written ? next : null;
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var current = await GetAsync(id, ct).ConfigureAwait(false);
            if (current is null)
                return null;
            var next = update(current);
            await store.SetAsync(Entity(SessionKind, id), next, ct).ConfigureAwait(false);
            return next;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Writes a terminal session once, releases its lock and keeps the history bounded.
    /// Returns null when another process already finished the record, so playtime and the play
    /// session are not applied twice.</summary>
    public async Task<LocalSession?> FinishAsync(
        LocalSession session,
        CancellationToken ct = default)
    {
        LocalSession? updated = null;
        if (_atomic is not null)
        {
            var transitioned = false;
            LocalSession? next = null;
            var result = await _atomic.UpdateAsync<LocalSession>(
                Entity(SessionKind, session.Id),
                current =>
                {
                    transitioned = current.State is LocalSessionStates.Starting
                        or LocalSessionStates.Running;
                    next = transitioned ? session : current;
                    return next;
                },
                ct).ConfigureAwait(false);
            if (result.Written && transitioned)
                updated = next;
        }
        else
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var current = await GetAsync(session.Id, ct).ConfigureAwait(false);
                if (current is not null
                    && current.State is LocalSessionStates.Starting or LocalSessionStates.Running)
                {
                    await store.SetAsync(
                        Entity(SessionKind, session.Id), session, ct).ConfigureAwait(false);
                    updated = session;
                }
            }
            finally
            {
                _gate.Release();
            }
        }

        await ReleaseLockAsync(session.GameId, session.Id, ct).ConfigureAwait(false);
        await PruneAsync(ct).ConfigureAwait(false);
        return updated;
    }

    /// <summary>Finishes a running record whose durable process session is gone and marks a
    /// legacy pid-only record abandoned. Called by read surfaces; it never kills a process.</summary>
    public async Task<IReadOnlyList<LocalSession>> ReconcileAsync(
        CancellationToken ct = default)
    {
        var sessions = await ListAsync(ct).ConfigureAwait(false);
        foreach (var session in sessions)
        {
            if (session.State is not (LocalSessionStates.Starting or LocalSessionStates.Running))
                continue;
            if (ResolveProcess(session) is { } process)
            {
                if (!process.HasExited)
                    continue;
                await FinishGoneAsync(session, process.ExitCode, ct).ConfigureAwait(false);
                continue;
            }

            if (processSessions is not null && session.ProcessSessionId is { Length: > 0 })
            {
                // The ledger no longer knows this session (pruned or a different data root).
                await FinishGoneAsync(session, exitCode: null, ct).ConfigureAwait(false);
                continue;
            }

            if (LibrarySessionProcess.IsAlive(session))
                continue;
            if (session.State == LocalSessionStates.Starting
                && session.ProcessId is null
                && DateTimeOffset.UtcNow - session.StartedAt < StartingGrace)
            {
                continue;
            }

            var abandoned = session with
            {
                State = LocalSessionStates.Abandoned,
                EndedAt = DateTimeOffset.UtcNow,
                Error = "The process is no longer alive and no terminal update was recorded.",
            };
            await UpdateAsync(session.Id, _ => abandoned, ct).ConfigureAwait(false);
            await ReleaseLockAsync(session.GameId, session.Id, ct).ConfigureAwait(false);
        }

        return await ListAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Stops a running record through its durable process session, falling back to a
    /// pid whose start time still matches. Returns true when the record no longer runs.</summary>
    public async Task<bool> StopAsync(LocalSession session, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        var current = await GetAsync(session.Id, ct).ConfigureAwait(false);
        if (current is null)
            return false;
        if (current.State is not (LocalSessionStates.Starting or LocalSessionStates.Running))
            return true;

        if (ResolveProcess(current) is { } process)
        {
            if (process.HasExited)
            {
                await FinishGoneAsync(current, process.ExitCode, ct).ConfigureAwait(false);
                return true;
            }

            try
            {
                await process.StopAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                return false;
            }

            await FinishStoppedAsync(current, ct).ConfigureAwait(false);
            return true;
        }

        if (processSessions is not null && current.ProcessSessionId is { Length: > 0 })
        {
            await FinishGoneAsync(current, exitCode: null, ct).ConfigureAwait(false);
            return true;
        }

        if (current.ProcessId is { } pid && LibrarySessionProcess.IsAlive(current))
        {
            try
            {
                using var gameProcess = Process.GetProcessById(pid);
                gameProcess.Kill(entireProcessTree: true);
            }
            catch (Exception exception) when (exception is
                ArgumentException or InvalidOperationException
                or System.ComponentModel.Win32Exception or NotSupportedException)
            {
                return false;
            }

            await FinishStoppedAsync(current, ct).ConfigureAwait(false);
            return true;
        }

        await FinishGoneAsync(current, exitCode: null, ct).ConfigureAwait(false);
        return true;
    }

    private IProcessSession? ResolveProcess(LocalSession session) =>
        processSessions is not null && session.ProcessSessionId is { Length: > 0 } id
            ? processSessions.Find(id)
            : null;

    private async Task FinishGoneAsync(
        LocalSession session,
        int? exitCode,
        CancellationToken ct)
    {
        var state = exitCode is not null and not 0
            ? LocalSessionStates.Failed
            : LocalSessionStates.Exited;
        var error = session.Error
            ?? (state == LocalSessionStates.Failed
                ? $"The game exited with code {exitCode}."
                : null);
        await FinishTerminalAsync(session, state, exitCode, error, ct).ConfigureAwait(false);
    }

    private Task FinishStoppedAsync(LocalSession session, CancellationToken ct) =>
        FinishTerminalAsync(
            session,
            LocalSessionStates.Stopped,
            exitCode: null,
            error: "Stopped by request.",
            ct);

    private async Task FinishTerminalAsync(
        LocalSession session,
        string state,
        int? exitCode,
        string? error,
        CancellationToken ct)
    {
        var endedAt = DateTimeOffset.UtcNow;
        var playtime = (long)Math.Max(0, (endedAt - session.StartedAt).TotalSeconds);
        var finished = session with
        {
            State = state,
            EndedAt = endedAt,
            ExitCode = exitCode,
            PlaytimeSeconds = playtime,
            Error = error,
        };
        var updated = await FinishAsync(finished, ct).ConfigureAwait(false);
        if (updated is null)
            return;

        await FinishPlayAsync(session, state, endedAt, playtime, exitCode, error, ct)
            .ConfigureAwait(false);
        if (games is not null)
        {
            try
            {
                await games.UpdateAsync(
                    session.GameId,
                    game => game with
                    {
                        PlaytimeSeconds = game.PlaytimeSeconds + playtime,
                    },
                    ct).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // The session row is authoritative; a later status can repair the aggregate.
            }
        }
    }

    private async Task FinishPlayAsync(
        LocalSession session,
        string state,
        DateTimeOffset endedAt,
        long playtime,
        int? exitCode,
        string? error,
        CancellationToken ct)
    {
        if (playTracker is null)
            return;
        try
        {
            await playTracker.FinishAsync(
                session.Id,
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
                    Started: session.ProcessId is not null,
                    Successful: state == LocalSessionStates.Exited),
                ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The process ledger already settled the record; a play write is observability.
        }
    }

    private async Task<bool> TryAcquireLockAsync(
        LocalSession session,
        CancellationToken ct)
    {
        if (_atomic is not null)
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var result = await _atomic.TryAddAsync(
                    Entity(LockKind, session.GameId),
                    new LibraryLaunchLock(
                        session.GameId, session.ProfileId, session.Id, session.StartedAt),
                    ct).ConfigureAwait(false);
                if (result.Written)
                    return true;

                var existing = await store.GetAsync<LibraryLaunchLock>(
                    Entity(LockKind, session.GameId), ct).ConfigureAwait(false);
                if (existing is null)
                    continue;
                if (existing.SessionId.Equals(session.Id, StringComparison.Ordinal))
                    return false;
                var active = await GetAsync(existing.SessionId, ct).ConfigureAwait(false);
                if (active is not null && IsLockHeld(active))
                    return false;
                if (active is not null)
                {
                    await UpdateAsync(
                        active.Id,
                        current => current with
                        {
                            State = LocalSessionStates.Abandoned,
                            EndedAt = DateTimeOffset.UtcNow,
                            Error = "The launch lock outlived its session.",
                        },
                        ct).ConfigureAwait(false);
                }

                var replacement = new LibraryLaunchLock(
                    session.GameId, session.ProfileId, session.Id, session.StartedAt);
                var claimed = await _atomic.UpdateAsync<LibraryLaunchLock>(
                    Entity(LockKind, session.GameId),
                    current => current.SessionId.Equals(existing.SessionId, StringComparison.Ordinal)
                        ? replacement
                        : current,
                    ct).ConfigureAwait(false);
                if (claimed.Written
                    && claimed.Value?.SessionId.Equals(session.Id, StringComparison.Ordinal) == true)
                {
                    return true;
                }
            }

            return false;
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var existing = await store.GetAsync<LibraryLaunchLock>(
                Entity(LockKind, session.GameId), ct).ConfigureAwait(false);
            if (existing is not null)
            {
                var active = await GetAsync(existing.SessionId, ct).ConfigureAwait(false);
                if (active is not null && IsLockHeld(active))
                    return false;
                if (active is not null)
                {
                    await store.SetAsync(
                        Entity(SessionKind, active.Id),
                        active with
                        {
                            State = LocalSessionStates.Abandoned,
                            EndedAt = DateTimeOffset.UtcNow,
                            Error = "The launch lock outlived its session.",
                        },
                        ct).ConfigureAwait(false);
                }

                await store.DeleteAsync<LibraryLaunchLock>(
                    Entity(LockKind, session.GameId), ct).ConfigureAwait(false);
            }

            await store.SetAsync(
                Entity(LockKind, session.GameId),
                new LibraryLaunchLock(
                    session.GameId, session.ProfileId, session.Id, session.StartedAt),
                ct).ConfigureAwait(false);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task ReleaseLockAsync(
        string gameId,
        string sessionId,
        CancellationToken ct)
    {
        var lockEntity = Entity(LockKind, gameId);
        var existing = await store.GetAsync<LibraryLaunchLock>(lockEntity, ct)
            .ConfigureAwait(false);
        if (existing is not null
            && existing.SessionId.Equals(sessionId, StringComparison.Ordinal))
        {
            await store.DeleteAsync<LibraryLaunchLock>(lockEntity, ct).ConfigureAwait(false);
        }
    }

    private bool IsLockHeld(LocalSession session)
    {
        if (session.State is not (LocalSessionStates.Starting or LocalSessionStates.Running))
            return false;
        if (ResolveProcess(session) is { } process)
            return !process.HasExited;
        if (processSessions is not null && session.ProcessSessionId is { Length: > 0 })
            return false;
        if (session.State == LocalSessionStates.Starting
            && session.ProcessId is null
            && DateTimeOffset.UtcNow - session.StartedAt < StartingGrace)
        {
            return true;
        }

        return LibrarySessionProcess.IsAlive(session);
    }

    private async Task PruneAsync(CancellationToken ct)
    {
        var sessions = await ListAsync(ct).ConfigureAwait(false);
        var ended = sessions
            .Where(session => session.State is not (LocalSessionStates.Starting
                or LocalSessionStates.Running))
            .OrderByDescending(session => session.EndedAt ?? session.StartedAt)
            .Skip(RetainedSessions)
            .ToArray();
        foreach (var session in ended)
        {
            await store.DeleteAsync<LocalSession>(
                Entity(SessionKind, session.Id), ct).ConfigureAwait(false);
        }
    }

    private static EntityRef Entity(string kind, string id) => new(kind, id);
}

/// <summary>Verifies a recorded pid against its start time so a reused pid is never treated as the
/// game. It only reads process metadata and never signals.</summary>
internal static class LibrarySessionProcess
{
    internal static bool IsAlive(LocalSession session)
    {
        if (session.ProcessId is not { } pid)
            return false;
        try
        {
            using var process = Process.GetProcessById(pid);
            if (process.HasExited)
                return false;
            if (session.ProcessStartedAt is { } started)
            {
                var actual = process.StartTime.ToUniversalTime();
                if (Math.Abs((actual - started.UtcDateTime).TotalSeconds) > 3)
                    return false;
            }

            return true;
        }
        catch (Exception exception) when (exception is
            ArgumentException or InvalidOperationException
            or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return false;
        }
    }
}

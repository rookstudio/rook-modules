using System.Diagnostics;
using Re.Abi;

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
internal sealed class LibrarySessionRepository(IStore store)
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

    /// <summary>Writes a terminal session, releases its lock and keeps the history bounded.</summary>
    public async Task<LocalSession?> FinishAsync(
        LocalSession session,
        CancellationToken ct = default)
    {
        var updated = await UpdateAsync(session.Id, _ => session, ct).ConfigureAwait(false);
        await ReleaseLockAsync(session.GameId, session.Id, ct).ConfigureAwait(false);
        await PruneAsync(ct).ConfigureAwait(false);
        return updated;
    }

    /// <summary>Marks a running record abandoned when its process is gone. Called by read
    /// surfaces; it never kills a process.</summary>
    public async Task<IReadOnlyList<LocalSession>> ReconcileAsync(
        CancellationToken ct = default)
    {
        var sessions = await ListAsync(ct).ConfigureAwait(false);
        foreach (var session in sessions)
        {
            if (session.State is not (LocalSessionStates.Starting or LocalSessionStates.Running))
                continue;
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

    private static bool IsLockHeld(LocalSession session)
    {
        if (session.State is not (LocalSessionStates.Starting or LocalSessionStates.Running))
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

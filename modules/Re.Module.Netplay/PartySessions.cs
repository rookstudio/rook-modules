using System.Text.Json;
using System.Text.RegularExpressions;
using Re.GameKit;
using Re.Platform;

namespace Re.Module.Netplay;

/// <summary>One background or foreground netplay session. The record is deliberately a small
/// local capability index: it carries the invite code or local address so a later `party status`
/// can show it without keeping a module process alive. A record also names the durable process
/// session, so status and leave work after the CLI process is gone.</summary>
internal sealed record PartySessionRecord(
    string SessionId,
    string Role,
    string OperationId,
    string GameId,
    string? Code,
    string? Address,
    int Port,
    int? UdpPort,
    DateTimeOffset StartedAt,
    DateTimeOffset ExpiresAt,
    string Status,
    string? Error,
    string? ProcessSessionId = null,
    int? ProcessId = null,
    bool Admission = false,
    int? ControlPort = null,
    string? ControlToken = null);

internal sealed record PartySessionClaim(Guid Token, int ProcessId, DateTimeOffset StartedAt);

/// <summary>Exclusive claim on one session id while its sidecar is being started and its durable
/// record is being written. The reservation holds an OS file lock on a stable per-id lock file;
/// disposing deletes the claim metadata only while its unique owner token still matches, then
/// releases the lock. A crashed process drops the lock automatically, so a stale claim can be
/// replaced under the lock without timestamp-based delete races.</summary>
internal sealed class PartySessionReservation : IDisposable
{
    private readonly string _claimPath;
    private readonly Guid _token;
    private readonly JsonSerializerOptions _json;
    private FileStream? _lock;

    internal PartySessionReservation(
        FileStream lockStream,
        string claimPath,
        Guid token,
        JsonSerializerOptions json)
    {
        _lock = lockStream;
        _claimPath = claimPath;
        _token = token;
        _json = json;
    }

    public void Dispose()
    {
        var stream = Interlocked.Exchange(ref _lock, null);
        if (stream is null)
            return;
        try
        {
            if (OwnsClaim())
            {
                try
                {
                    File.Delete(_claimPath);
                }
                catch (Exception exception) when (
                    exception is IOException or UnauthorizedAccessException)
                {
                    // The next owner replaces a leftover claim while holding the same lock.
                }
            }
        }
        finally
        {
            stream.Dispose();
        }
    }

    private bool OwnsClaim()
    {
        try
        {
            var info = new FileInfo(_claimPath);
            if (!info.Exists || info.LinkTarget is not null)
                return false;
            var claim = JsonSerializer.Deserialize<PartySessionClaim>(
                File.ReadAllText(_claimPath), _json);
            return claim is not null && claim.Token == _token;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }
}

/// <summary>Atomic per-session records and telemetry under the user's data root. Invite codes are
/// capabilities, so the directory is private on Unix and every write is a temp-file rename. A
/// record is an operational hint, not a trust anchor: every command still verifies the durable
/// process session and the sidecar before acting on it.</summary>
internal sealed class PartySessionStore(IPlatformPaths paths)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false,
    };

    private static readonly Regex SafeId = new(
        "^[A-Za-z0-9][A-Za-z0-9_.-]{7,63}$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    internal string Root { get; } =
        Path.Combine(paths.DataHome, "rook", "netplay", "sessions");

    private string TelemetryRoot => Path.Combine(Root, "telemetry");

    internal bool IsValidId(string? id) =>
        id is { Length: >= 8 and <= 64 } && SafeId.IsMatch(id);

    /// <summary>Creates the private session directory and its separate telemetry directory and
    /// verifies neither is a link.</summary>
    private void EnsureRoot()
    {
        if (new DirectoryInfo(Root).LinkTarget is not null)
        {
            throw new PathSafetyException(
                $"Refusing to write a session record through linked '{Root}'.");
        }
        Directory.CreateDirectory(Root);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(
                Root,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        if (new DirectoryInfo(TelemetryRoot).LinkTarget is not null)
        {
            throw new PathSafetyException(
                $"Refusing to write telemetry through linked '{TelemetryRoot}'.");
        }
        Directory.CreateDirectory(TelemetryRoot);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(
                TelemetryRoot,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    /// <summary>Claims one session id before its sidecar starts. A stable per-id lock file is
    /// opened with <see cref="FileShare.None"/>; the OS lock is the atomic ownership primitive and
    /// is released automatically if the process crashes. The claim metadata is rewritten only
    /// while holding that lock, so stale claims are replaced without check-then-delete races.</summary>
    internal PartySessionReservation? TryReserve(string sessionId)
    {
        if (!IsValidId(sessionId))
            throw new ArgumentException("The session id is not safe.", nameof(sessionId));
        EnsureRoot();
        var claim = ClaimPath(sessionId);
        var lockPath = LockPath(sessionId);
        if (new FileInfo(claim).LinkTarget is not null)
            throw new PathSafetyException($"Refusing to reserve through linked '{claim}'.");
        if (new FileInfo(lockPath).LinkTarget is not null)
            throw new PathSafetyException($"Refusing to reserve through linked '{lockPath}'.");

        FileStream lockStream;
        try
        {
            lockStream = new FileStream(
                lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException) when (File.Exists(lockPath))
        {
            // Another live reservation owns this session id.
            return null;
        }

        try
        {
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(
                    lockPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            var token = Guid.NewGuid();
            var bytes = JsonSerializer.SerializeToUtf8Bytes(
                new PartySessionClaim(token, Environment.ProcessId, DateTimeOffset.UtcNow), Json);
            using (var set = new ConfinedFileSet(Root))
            {
                set.Write(
                    sessionId + ".claim",
                    bytes,
                    OperatingSystem.IsWindows()
                        ? null
                        : UnixFileMode.UserRead | UnixFileMode.UserWrite);
                set.Commit();
            }
            return new PartySessionReservation(lockStream, claim, token, Json);
        }
        catch
        {
            lockStream.Dispose();
            throw;
        }
    }

    internal string TelemetryPath(string sessionId) =>
        Path.Combine(TelemetryRoot, sessionId + ".json");

    internal string? ReadTelemetry(string sessionId)
    {
        if (!IsValidId(sessionId))
            return null;
        try
        {
            if (new DirectoryInfo(Root).LinkTarget is not null
                || new DirectoryInfo(TelemetryRoot).LinkTarget is not null)
            {
                return null;
            }
            var path = TelemetryPath(sessionId);
            var info = new FileInfo(path);
            if (!info.Exists || info.LinkTarget is not null)
                return null;
            return File.ReadAllText(path);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or PathSafetyException)
        {
            return null;
        }
    }

    internal void DeleteTelemetry(string sessionId)
    {
        if (!IsValidId(sessionId))
            return;
        try
        {
            if (new DirectoryInfo(Root).LinkTarget is not null
                || new DirectoryInfo(TelemetryRoot).LinkTarget is not null)
            {
                return;
            }
            var path = TelemetryPath(sessionId);
            var info = new FileInfo(path);
            if (info.LinkTarget is null && info.Exists)
                File.Delete(path);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or PathSafetyException)
        {
            // A stale telemetry file is harmless; a later session start retries the cleanup.
        }
    }

    internal void Write(PartySessionRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (!IsValidId(record.SessionId))
            throw new ArgumentException("The session id is not safe.", nameof(record));
        EnsureRoot();
        var relative = record.SessionId + ".json";
        var bytes = JsonSerializer.SerializeToUtf8Bytes(record, Json);
        using (var set = new ConfinedFileSet(Root))
        {
            set.Write(
                relative,
                bytes,
                OperatingSystem.IsWindows()
                    ? null
                    : UnixFileMode.UserRead | UnixFileMode.UserWrite);
            set.Commit();
        }
    }

    internal PartySessionRecord? Read(string sessionId)
    {
        if (!IsValidId(sessionId))
            return null;
        try
        {
            return JsonSerializer.Deserialize<PartySessionRecord>(
                File.ReadAllText(PathFor(sessionId)), Json);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    internal IReadOnlyList<PartySessionRecord> List()
    {
        if (!Directory.Exists(Root))
            return [];
        var records = new List<PartySessionRecord>();
        foreach (var path in Directory.EnumerateFiles(Root, "*.json").Order(StringComparer.Ordinal))
        {
            try
            {
                var record = JsonSerializer.Deserialize<PartySessionRecord>(
                    File.ReadAllText(path), Json);
                if (record is not null && IsValidId(record.SessionId))
                    records.Add(record);
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException or JsonException)
            {
                // A malformed record is ignored; status must not fail because one file was
                // truncated by a killed process.
            }
        }
        return records
            .OrderByDescending(record => record.StartedAt)
            .ToArray();
    }

    internal void Remove(string sessionId)
    {
        if (!IsValidId(sessionId))
            return;
        try
        {
            if (new DirectoryInfo(Root).LinkTarget is not null)
                return;
            using (var set = new ConfinedFileSet(Root))
            {
                set.Remove(sessionId + ".json");
                set.Commit();
            }
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or PathSafetyException)
        {
            // A stale record is harmless; the durable process session is the source of truth.
        }
        DeleteTelemetry(sessionId);
    }

    private string PathFor(string sessionId) =>
        Path.Combine(Root, sessionId + ".json");

    private string ClaimPath(string sessionId) =>
        Path.Combine(Root, sessionId + ".claim");

    private string LockPath(string sessionId) =>
        Path.Combine(Root, sessionId + ".lock");
}

using System.Text.Json;
using System.Text.RegularExpressions;
using Re.GameKit;
using Re.Platform;

namespace Re.Module.Netplay;

/// <summary>One daemon-hosted or foreground netplay session. The record is deliberately a small
/// local capability index: it carries the invite code or local address so a later `party status`
/// can show it without keeping a module process alive. A background record also names the durable
/// process session, so status and leave work after the daemon operation is gone.</summary>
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

/// <summary>Atomic per-session records under the user's data root. Invite codes are capabilities,
/// so the directory is private on Unix and every write is a temp-file rename. A record is an
/// operational hint, not a trust anchor: every command still verifies the daemon operation and the
/// sidecar before acting on it.</summary>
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

    internal bool IsValidId(string? id) =>
        id is { Length: >= 8 and <= 64 } && SafeId.IsMatch(id);

    internal void Write(PartySessionRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (!IsValidId(record.SessionId))
            throw new ArgumentException("The session id is not safe.", nameof(record));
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
            using var set = new ConfinedFileSet(Root);
            set.Remove(sessionId + ".json");
            set.Commit();
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or PathSafetyException)
        {
            // A stale record is harmless; the daemon operation is the source of truth.
        }
    }

    private string PathFor(string sessionId) =>
        Path.Combine(Root, sessionId + ".json");
}

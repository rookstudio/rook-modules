using Re.Abi;
using Re.Platform;
using Re.Product;

namespace Re.Module.Netplay;

/// <summary>The durable party record as one invite source: only a running host session with an
/// unexpired RLPARTY1 code is publishable. The source reads local state and never contacts the
/// sidecar, so a Discord presence tick cannot start or extend a session.</summary>
internal sealed class NetplayPartyInviteSource(
    PartySessionStore sessions,
    TimeProvider time,
    IProcessSessions? processes = null) : IPartyInviteSource
{
    /// <inheritdoc />
    public string SourceId => "netplay";

    /// <inheritdoc />
    public Task<ActivePartyInvite?> CurrentAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var now = time.GetUtcNow();
        var record = sessions.List()
            .Where(session =>
                string.Equals(session.Role, "host", StringComparison.Ordinal)
                && string.Equals(session.Status, "running", StringComparison.Ordinal)
                && session.Code is { Length: > 0 }
                && session.ExpiresAt > now
                && SidecarIsLive(session))
            .OrderByDescending(session => session.StartedAt)
            .FirstOrDefault();
        return Task.FromResult(record is null
            ? null
            : new ActivePartyInvite(
                record.SessionId,
                record.GameId,
                record.Code!,
                record.ExpiresAt));
    }

    private bool SidecarIsLive(PartySessionRecord record)
    {
        if (string.IsNullOrWhiteSpace(record.ProcessSessionId) || processes is null)
            return true;
        return processes.Find(record.ProcessSessionId) is { HasExited: false };
    }
}

/// <summary>Adapts the existing party join command to the shared joiner seam. The Discord surface
/// only calls this after explicit consent; the underlying command still validates the invite,
/// starts the sidecar and honours its own --yes gate.</summary>
internal sealed class NetplayPartyJoinService(IPartyOperations operations) : IPartyJoinService
{
    /// <inheritdoc />
    public string SourceId => "netplay";

    /// <inheritdoc />
    public Task<ProductCommandResult> JoinAsync(
        string code,
        bool launch,
        string? instance,
        bool confirmed,
        IExecutionContext context,
        CancellationToken ct = default) =>
        operations.ExecuteAsync(
            "party.join",
            new PartyJoinInput(
                code,
                Instance: instance,
                Launch: launch,
                Yes: confirmed),
            context,
            ct);
}

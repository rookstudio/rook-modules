using Re.Abi;
using Re.Product;

namespace Re.Module.Netplay;

/// <summary>The durable party record as one invite source: only a running host session with an
/// unexpired RLPARTY1 code is publishable. The source reads local state and never contacts the
/// sidecar, so a Discord presence tick cannot start or extend a session.</summary>
internal sealed class NetplayPartyInviteSource(
    PartySessionStore sessions,
    TimeProvider time) : IPartyInviteSource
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
                && session.ExpiresAt > now)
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
}

/// <summary>Adapts the existing party join command to the shared joiner seam. The Discord surface
/// only calls this after explicit consent; the underlying command still validates the invite,
/// starts the sidecar and honours its own --yes gate.</summary>
internal sealed class NetplayPartyJoinService(NetplayOperations operations) : IPartyJoinService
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

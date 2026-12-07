using Re.Application.Operations;

namespace Re.Module.Netplay;

/// <summary>The daemon surface used by the netplay provider. The module submits a normal `rl party`
/// command so the daemon owns the command child; the child's sidecar is a durable process session.
/// Status and leave resolve that session through the shared ledger, not a second netplay-specific
/// daemon protocol.</summary>
internal interface INetplayDaemon
{
    bool IsConfigured { get; }

    /// <summary>Starts the daemon when absent and waits until it accepts the socket.</summary>
    Task EnsureRunningAsync(CancellationToken ct);

    /// <summary>Submits a hosted command and returns its daemon operation id.</summary>
    Task SubmitCommandAsync(
        IReadOnlyList<string> argv,
        string operationId,
        TimeSpan timeout,
        CancellationToken ct);

    /// <summary>Returns the current daemon status for the requested operation ids.</summary>
    Task<IReadOnlyDictionary<string, string>> StatusesAsync(
        IReadOnlyCollection<string> operationIds,
        CancellationToken ct);

    /// <summary>Requests cancellation of one daemon operation. False means it was not hosted.</summary>
    Task<bool> CancelAsync(string operationId, CancellationToken ct);
}

/// <summary>Adapts the launcher's daemon gateway to the netplay commands.</summary>
internal sealed class NetplayDaemon(DaemonGateway gateway) : INetplayDaemon
{
    public bool IsConfigured => true;

    public async Task EnsureRunningAsync(CancellationToken ct)
    {
        if (await gateway.IsRunningAsync(ct).ConfigureAwait(false))
            return;
        var lifecycle = await gateway.StartAsync(ct).ConfigureAwait(false);
        if (lifecycle is not (DaemonLifecycle.Started or DaemonLifecycle.AlreadyRunning))
        {
            throw new InvalidOperationException(
                lifecycle == DaemonLifecycle.StartTimedOut
                    ? "The daemon did not start in time; run `rl daemon status` and retry."
                    : $"The daemon could not be started ({lifecycle}).");
        }
    }

    public async Task SubmitCommandAsync(
        IReadOnlyList<string> argv,
        string operationId,
        TimeSpan timeout,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(argv);
        ArgumentException.ThrowIfNullOrWhiteSpace(operationId);
        await EnsureRunningAsync(ct).ConfigureAwait(false);
        var request = new DaemonRequest(
            DaemonProtocol.Command,
            OperationId: operationId,
            Argv: argv,
            TimeoutSeconds: Math.Clamp(
                (int)Math.Ceiling(timeout.TotalSeconds),
                1,
                24 * 60 * 60));
        var acknowledged = false;
        await foreach (var frame in gateway.SendAsync(request, ct).ConfigureAwait(false))
        {
            if (frame.Type == DaemonFrame.Error)
                throw new InvalidOperationException(
                    frame.Message ?? "The daemon refused the netplay session.");
            if (frame.Type == DaemonFrame.Ack)
            {
                acknowledged = true;
                break;
            }
        }
        if (!acknowledged)
            throw new InvalidOperationException(
                "The daemon ended the request without acknowledging the netplay session.");
    }

    public async Task<IReadOnlyDictionary<string, string>> StatusesAsync(
        IReadOnlyCollection<string> operationIds,
        CancellationToken ct)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (operationIds.Count == 0 || !await gateway.IsRunningAsync(ct).ConfigureAwait(false))
            return result;
        await foreach (var frame in gateway.SendAsync(
                new DaemonRequest(DaemonProtocol.List), ct).ConfigureAwait(false))
        {
            if (frame.Type == DaemonFrame.Error)
                return result;
            foreach (var operation in frame.Ops ?? [])
            {
                if (operationIds.Contains(operation.OperationId))
                    result[operation.OperationId] = operation.Status;
            }
        }
        return result;
    }

    public async Task<bool> CancelAsync(string operationId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationId);
        if (!await gateway.IsRunningAsync(ct).ConfigureAwait(false))
            return false;
        return await gateway.CancelAsync(operationId, ct).ConfigureAwait(false);
    }
}

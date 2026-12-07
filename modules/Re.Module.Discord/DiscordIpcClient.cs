using System.Net.Sockets;
using Re.Platform;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Re.Module.Discord;

/// <summary>One Discord join event. A direct ACTIVITY_JOIN carries a secret; a join request
/// carries no secret and must be approved by a person before anything is joined.</summary>
internal sealed record DiscordJoinRequest(string? Secret, bool Request);

/// <summary>The local Discord RPC operations this module owns: handshake, SET_ACTIVITY and the
/// join event stream. OAuth, friend graphs and the Social SDK stay outside this interface.</summary>
internal interface IDiscordIpc : IAsyncDisposable
{
    bool IsConnected { get; }

    string? Endpoint { get; }

    string? LastError { get; }

    event Action<DiscordJoinRequest>? JoinRequested;

    Task ConnectAsync(string clientId, CancellationToken ct);

    Task SetActivityAsync(DiscordActivity? activity, CancellationToken ct);
}

internal sealed class DiscordIpcClient(Func<IDiscordTransport>? transportFactory = null) : IDiscordIpc
{
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(5);

    private readonly Func<IDiscordTransport> _transportFactory =
        transportFactory ?? (() => new DiscordPipeTransport(new SystemEnvironment()));

    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private IDiscordTransport? _transport;
    private CancellationTokenSource? _readerCts;
    private Task? _reader;
    private string? _lastError;

    public event Action<DiscordJoinRequest>? JoinRequested;

    public bool IsConnected => _transport is { IsConnected: true };

    public string? Endpoint => _transport?.Endpoint;

    public string? LastError => _lastError;

    public async Task ConnectAsync(string clientId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        await DisposeAsync().ConfigureAwait(false);

        var transport = _transportFactory();
        await transport.ConnectAsync(ct).ConfigureAwait(false);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(HandshakeTimeout);

            var handshake = new JsonObject
            {
                ["v"] = 1,
                ["client_id"] = clientId,
            };
            await WriteFrameAsync(
                transport, DiscordOpcodes.Handshake, Utf8(handshake), timeout.Token)
                .ConfigureAwait(false);

            var frame = await DiscordFrameCodec.ReadAsync(transport, timeout.Token)
                .ConfigureAwait(false);
            while (frame.Opcode == DiscordOpcodes.Ping)
            {
                await WriteFrameAsync(
                    transport, DiscordOpcodes.Pong, frame.Payload, timeout.Token)
                    .ConfigureAwait(false);
                frame = await DiscordFrameCodec.ReadAsync(transport, timeout.Token)
                    .ConfigureAwait(false);
            }

            if (frame.Opcode == DiscordOpcodes.Close)
                throw new DiscordUnavailableException("Discord closed the Rich Presence handshake.");
            ThrowIfError(frame);
            _transport = transport;
            var readerCts = new CancellationTokenSource();
            _readerCts = readerCts;
            _reader = Task.Run(
                () => ReadLoopAsync(transport, readerCts.Token), CancellationToken.None);
        }
        catch (OperationCanceledException exception) when (!ct.IsCancellationRequested)
        {
            await transport.DisposeAsync().ConfigureAwait(false);
            throw new DiscordUnavailableException(
                "Discord did not answer the Rich Presence handshake in time.", exception);
        }
        catch
        {
            await transport.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task SetActivityAsync(DiscordActivity? activity, CancellationToken ct)
    {
        var transport = _transport;
        if (transport is null || !transport.IsConnected)
            throw new DiscordUnavailableException("Discord is not connected.");
        _lastError = null;

        var arguments = new JsonObject
        {
            ["pid"] = activity?.ProcessId ?? Environment.ProcessId,
        };
        if (activity is not null)
        {
            var body = new JsonObject
            {
                ["details"] = activity.Details,
            };
            if (!string.IsNullOrWhiteSpace(activity.State))
                body["state"] = activity.State;
            if (activity.StartedAtUnix is { } startedAt)
                body["timestamps"] = new JsonObject { ["start"] = startedAt };
            if (activity.PartyId is { Length: > 0 } partyId)
            {
                var party = new JsonObject { ["id"] = partyId };
                if (activity.PartySize is { } size && activity.PartyMax is { } max)
                    party["size"] = new JsonArray(size, max);
                body["party"] = party;
            }
            if (activity.JoinSecret is { Length: > 0 } joinSecret)
                body["secrets"] = new JsonObject { ["join"] = joinSecret };
            body["instance"] = true;
            arguments["activity"] = body;
        }

        var payload = new JsonObject
        {
            ["cmd"] = "SET_ACTIVITY",
            ["args"] = arguments,
            ["nonce"] = Guid.NewGuid().ToString("N"),
        };

        try
        {
            await WriteFrameAsync(transport, DiscordOpcodes.Frame, Utf8(payload), ct)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is
            IOException or SocketException or ObjectDisposedException)
        {
            await DisposeAsync().ConfigureAwait(false);
            throw new DiscordUnavailableException(
                "Discord closed the local Rich Presence pipe.", exception);
        }
    }

    public async ValueTask DisposeAsync()
    {
        var transport = _transport;
        var readerCts = _readerCts;
        var reader = _reader;
        _transport = null;
        _readerCts = null;
        _reader = null;
        readerCts?.Cancel();
        if (transport is not null)
            await transport.DisposeAsync().ConfigureAwait(false);
        if (reader is not null)
        {
            try
            {
                await reader.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is TimeoutException or OperationCanceledException)
            {
                // The transport is already closed; a blocked reader has nothing left to observe.
            }
        }
        readerCts?.Dispose();
    }

    private async Task ReadLoopAsync(IDiscordTransport transport, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var frame = await DiscordFrameCodec.ReadAsync(transport, ct).ConfigureAwait(false);
                if (frame.Opcode == DiscordOpcodes.Ping)
                {
                    await WriteFrameAsync(
                        transport, DiscordOpcodes.Pong, frame.Payload, ct).ConfigureAwait(false);
                }
                else if (frame.Opcode == DiscordOpcodes.Close)
                {
                    break;
                }
                else if (frame.Opcode == DiscordOpcodes.Frame)
                {
                    ProcessFrame(frame);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception) when (exception is IOException or SocketException
            or ObjectDisposedException or InvalidDataException or EndOfStreamException
            or DiscordUnavailableException)
        {
            // The next presence tick observes IsConnected == false and reconnects.
        }
        finally
        {
            if (ReferenceEquals(_transport, transport))
                _transport = null;
            try
            {
                await transport.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
                // A closed pipe has no further cleanup contract.
            }
        }
    }

    private void ProcessFrame(DiscordFrame frame)
    {
        try
        {
            using var document = JsonDocument.Parse(frame.Payload);
            var root = document.RootElement;
            if (!root.TryGetProperty("evt", out var eventName))
            {
                _lastError = null;
                return;
            }

            var name = eventName.GetString();
            if (string.Equals(name, "ERROR", StringComparison.Ordinal))
            {
                _lastError = root.TryGetProperty("data", out var error)
                    && error.TryGetProperty("message", out var text)
                        ? text.GetString() ?? "Discord refused the Rich Presence request."
                        : "Discord refused the Rich Presence request.";
                return;
            }

            if (string.Equals(name, "ACTIVITY_JOIN", StringComparison.Ordinal))
            {
                var secret = ReadSecret(root);
                JoinRequested?.Invoke(new DiscordJoinRequest(secret, Request: false));
                return;
            }

            if (string.Equals(name, "ACTIVITY_JOIN_REQUEST", StringComparison.Ordinal))
                JoinRequested?.Invoke(new DiscordJoinRequest(null, Request: true));
        }
        catch (JsonException)
        {
            _lastError = "Discord returned a malformed Rich Presence response.";
        }
    }

    private static string? ReadSecret(JsonElement root) =>
        root.TryGetProperty("data", out var data)
        && data.TryGetProperty("secret", out var secret)
        && secret.ValueKind == JsonValueKind.String
            ? secret.GetString()
            : null;

    private async Task WriteFrameAsync(
        IDiscordTransport transport,
        int opcode,
        ReadOnlyMemory<byte> payload,
        CancellationToken ct)
    {
        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await transport.WriteAsync(
                DiscordFrameCodec.Encode(opcode, payload.Span), ct).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private static byte[] Utf8(JsonObject value) => Encoding.UTF8.GetBytes(value.ToJsonString());

    private static void ThrowIfError(DiscordFrame frame)
    {
        if (frame.Opcode != DiscordOpcodes.Frame)
            return;
        try
        {
            using var document = JsonDocument.Parse(frame.Payload);
            if (!document.RootElement.TryGetProperty("evt", out var eventName)
                || !string.Equals(eventName.GetString(), "ERROR", StringComparison.Ordinal))
            {
                return;
            }

            var message = document.RootElement.TryGetProperty("data", out var data)
                && data.TryGetProperty("message", out var text)
                    ? text.GetString()
                    : null;
            throw new DiscordUnavailableException(
                string.IsNullOrWhiteSpace(message)
                    ? "Discord refused the Rich Presence request."
                    : "Discord refused the Rich Presence request: " + message);
        }
        catch (JsonException exception)
        {
            throw new DiscordUnavailableException(
                "Discord returned a malformed Rich Presence response.", exception);
        }
    }

    /// <summary>The fallback environment for constructing a transport outside a module host. The
    /// module always injects the host's platform seam; this keeps the client usable in isolation.</summary>
    private sealed class SystemEnvironment : IPlatformEnvironment
    {
        public string? GetEnvironmentVariable(string name) =>
            Environment.GetEnvironmentVariable(name);

        public string GetFolderPath(Environment.SpecialFolder folder) =>
            Environment.GetFolderPath(folder);

        public string ExpandEnvironmentVariables(string value) =>
            Environment.ExpandEnvironmentVariables(value);

        public string UserName => Environment.UserName;

        public bool IsWindows => OperatingSystem.IsWindows();

        public bool IsLinux => OperatingSystem.IsLinux();
    }
}

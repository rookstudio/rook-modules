using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Re.Module.Netplay;

/// <summary>One guest as the host's control socket reports it. The id is the full endpoint id; a
/// state is `pending`, `approved`, or `denied`.</summary>
internal sealed record NetplayPeerView(string Id, string State, bool Connected);

/// <summary>The `list` answer: the host admission mode and its peers.</summary>
internal sealed record NetplayControlList(bool Admission, IReadOnlyList<NetplayPeerView> Peers);

/// <summary>A control command answer. The control token is never part of a response.</summary>
internal sealed record NetplayControlResponse(bool Ok, string? Error);

/// <summary>The narrow loopback control seam. Tests replace it to avoid a live sidecar.</summary>
internal interface INetplayControlClient
{
    Task<NetplayControlList?> ListAsync(int port, string token, CancellationToken ct);

    Task<NetplayControlResponse> CommandAsync(
        int port, string token, string command, string? guest, CancellationToken ct);
}

/// <summary>Talks to the `rook-net` host's loopback control socket: one `ROOKCTL1 &lt;token&gt;`
/// line, then one JSON request line, then one JSON response line. The token authenticates the peer
/// and is never logged or returned; every failure is a bounded, non-throwing hint.</summary>
internal sealed class NetplayControlClient : INetplayControlClient
{
    private const int MaxLineBytes = 8 * 1024;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(1);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<NetplayControlList?> ListAsync(
        int port, string token, CancellationToken ct)
    {
        var line = await TryExchangeAsync(
            port, token, BuildRequest("list", null), ct).ConfigureAwait(false);
        return line is null ? null : ParseList(line);
    }

    public async Task<NetplayControlResponse> CommandAsync(
        int port, string token, string command, string? guest, CancellationToken ct)
    {
        var line = await TryExchangeAsync(
            port, token, BuildRequest(command, guest), ct).ConfigureAwait(false);
        return line is null
            ? new NetplayControlResponse(false, "The netplay control socket is unreachable.")
            : ParseResponse(line);
    }

    /// <summary>Parses a `list` response line. A malformed or failed answer is `null`, never a
    /// reason for `party status` to fail.</summary>
    internal static NetplayControlList? ParseList(string line)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("ok", out var ok)
                || ok.ValueKind != JsonValueKind.True)
            {
                return null;
            }
            var admission = root.TryGetProperty("admission", out var mode)
                && mode.ValueKind == JsonValueKind.String
                && mode.GetString() == "prompt";
            var peers = new List<NetplayPeerView>();
            if (root.TryGetProperty("peers", out var array)
                && array.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in array.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object
                        || !item.TryGetProperty("id", out var id)
                        || id.ValueKind != JsonValueKind.String
                        || id.GetString() is not { Length: > 0 } peerId)
                    {
                        continue;
                    }
                    var state = item.TryGetProperty("state", out var stateValue)
                        && stateValue.ValueKind == JsonValueKind.String
                        ? stateValue.GetString() ?? "unknown"
                        : "unknown";
                    var connected = item.TryGetProperty("connected", out var live)
                        && live.ValueKind == JsonValueKind.True;
                    peers.Add(new NetplayPeerView(peerId, state, connected));
                }
            }
            return new NetplayControlList(admission, peers);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Parses a command answer line. A malformed answer is a failure hint.</summary>
    internal static NetplayControlResponse ParseResponse(string line)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("ok", out var ok))
            {
                return new NetplayControlResponse(false, "The control socket returned a bad answer.");
            }
            if (ok.ValueKind == JsonValueKind.True)
                return new NetplayControlResponse(true, null);
            var error = root.TryGetProperty("error", out var message)
                && message.ValueKind == JsonValueKind.String
                && message.GetString() is { Length: > 0 } text
                ? text
                : "The host refused the control command.";
            return new NetplayControlResponse(false, error);
        }
        catch (JsonException)
        {
            return new NetplayControlResponse(false, "The control socket returned a bad answer.");
        }
    }

    private static string BuildRequest(string command, string? guest)
    {
        var request = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["command"] = command,
        };
        if (guest is not null)
            request["guest"] = guest;
        return JsonSerializer.Serialize(request, Json);
    }

    private async Task<string?> TryExchangeAsync(
        int port, string token, string request, CancellationToken ct)
    {
        if (port is < 1 or > 65535 || string.IsNullOrEmpty(token))
            return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, port, timeout.Token)
                .ConfigureAwait(false);
            await using var stream = client.GetStream();
            var payload = Encoding.UTF8.GetBytes($"ROOKCTL1 {token}\n{request}\n");
            await stream.WriteAsync(payload, timeout.Token).ConfigureAwait(false);
            await stream.FlushAsync(timeout.Token).ConfigureAwait(false);
            return await ReadLineAsync(stream, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is SocketException or IOException
            or OperationCanceledException or InvalidOperationException)
        {
            return null;
        }
    }

    private static async Task<string> ReadLineAsync(NetworkStream stream, CancellationToken ct)
    {
        var chunk = new byte[1024];
        var line = new List<byte>(256);
        while (true)
        {
            var read = await stream.ReadAsync(chunk.AsMemory(), ct).ConfigureAwait(false);
            if (read == 0)
                throw new IOException("The control socket closed before a response line.");
            for (var index = 0; index < read; index++)
            {
                if (chunk[index] == (byte)'\n')
                {
                    var length = line.Count;
                    if (length > 0 && line[length - 1] == (byte)'\r')
                        length--;
                    return Encoding.UTF8.GetString(line.ToArray(), 0, length);
                }
                line.Add(chunk[index]);
                if (line.Count > MaxLineBytes)
                    throw new InvalidOperationException("The control answer line is too large.");
            }
        }
    }
}

using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Re.Module.Netplay;

namespace Re.Module.Netplay.Tests;

/// <summary>The control client is a tiny line protocol on loopback. These tests drive a real
/// `TcpListener` so the handshake, request/response framing, and failure mapping are exercised.</summary>
public sealed class NetplayControlClientTests
{
    [Fact]
    public async Task List_SendsTheAuthHandshakeAndParsesPeers()
    {
        await using var server = new LoopbackControlServer(_ =>
            "{\"ok\":true,\"admission\":\"prompt\",\"peers\":["
            + "{\"id\":\"peer123\",\"guest\":\"peer12345678\",\"state\":\"approved\","
            + "\"connected\":true}]}");
        var client = new NetplayControlClient();

        var list = await client.ListAsync(server.Port, "secret", CancellationToken.None);
        await server.Served;

        server.Handshake.Should().Be("ROOKCTL1 secret");
        JsonDocument.Parse(server.Request).RootElement
            .GetProperty("command").GetString().Should().Be("list");
        list.Should().NotBeNull();
        list!.Admission.Should().BeTrue();
        list.Peers.Should().ContainSingle().Which.Id.Should().Be("peer123");
        list.Peers[0].State.Should().Be("approved");
        list.Peers[0].Connected.Should().BeTrue();
    }

    [Fact]
    public async Task Approve_SendsTheCommandAndGuest()
    {
        await using var server = new LoopbackControlServer(_ =>
            "{\"ok\":true,\"id\":\"peer123\"}");
        var client = new NetplayControlClient();

        var response = await client.CommandAsync(
            server.Port, "secret", "approve", "peer1", CancellationToken.None);
        await server.Served;

        response.Ok.Should().BeTrue();
        response.Error.Should().BeNull();
        var request = JsonDocument.Parse(server.Request).RootElement;
        request.GetProperty("command").GetString().Should().Be("approve");
        request.GetProperty("guest").GetString().Should().Be("peer1");
    }

    [Fact]
    public async Task ErrorResponse_IsReturnedNotThrown()
    {
        await using var server = new LoopbackControlServer(_ =>
            "{\"ok\":false,\"error\":\"no such guest\"}");
        var client = new NetplayControlClient();

        var response = await client.CommandAsync(
            server.Port, "secret", "kick", "peer1", CancellationToken.None);
        await server.Served;

        response.Ok.Should().BeFalse();
        response.Error.Should().Be("no such guest");
    }

    [Fact]
    public async Task WrongToken_ReturnsTheServerAuthError()
    {
        await using var server = new LoopbackControlServer(handshake =>
            handshake == "ROOKCTL1 right"
                ? "{\"ok\":true}"
                : "{\"ok\":false,\"error\":\"unauthorized\"}");
        var client = new NetplayControlClient();

        var response = await client.CommandAsync(
            server.Port, "wrong", "list", null, CancellationToken.None);
        await server.Served;

        response.Ok.Should().BeFalse();
        response.Error.Should().Be("unauthorized");
    }

    [Fact]
    public async Task UnreachablePort_IsAQuietFailure()
    {
        var client = new NetplayControlClient();

        var list = await client.ListAsync(1, "secret", CancellationToken.None);
        var response = await client.CommandAsync(
            1, "secret", "approve", "peer1", CancellationToken.None);

        list.Should().BeNull();
        response.Ok.Should().BeFalse();
        response.Error.Should().NotBeNullOrEmpty();
    }

    /// <summary>One-connection loopback server: reads the handshake and request lines, then writes
    /// the response line. The response may depend on the received handshake.</summary>
    private sealed class LoopbackControlServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly Task _served;

        public LoopbackControlServer(Func<string, string> respond)
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _served = ServeAsync(respond);
        }

        public int Port { get; }

        public string Handshake { get; private set; } = string.Empty;

        public string Request { get; private set; } = string.Empty;

        public Task Served => _served;

        public async ValueTask DisposeAsync()
        {
            _listener.Stop();
            try
            {
                await _served.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // A failed serve is reported by the assertions; disposal stays best-effort.
            }
        }

        private async Task ServeAsync(Func<string, string> respond)
        {
            using var client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false);
            await using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.UTF8);
            Handshake = await reader.ReadLineAsync().ConfigureAwait(false) ?? string.Empty;
            Request = await reader.ReadLineAsync().ConfigureAwait(false) ?? string.Empty;
            var payload = Encoding.UTF8.GetBytes(respond(Handshake) + "\n");
            await stream.WriteAsync(payload).ConfigureAwait(false);
            await stream.FlushAsync().ConfigureAwait(false);
        }
    }
}

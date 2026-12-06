using System.IO.Pipes;
using Re.Platform;
using System.Net.Sockets;
using Re.Module.Sdk;

namespace Re.Module.Discord;

/// <summary>A byte transport for one Discord IPC endpoint. The interface keeps frame parsing and
/// activity policy testable without a running Discord client.</summary>
internal interface IDiscordTransport : IAsyncDisposable
{
    bool IsConnected { get; }

    string? Endpoint { get; }

    Task ConnectAsync(CancellationToken ct);

    ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct);

    ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct);
}

internal sealed class DiscordUnavailableException : Exception
{
    internal DiscordUnavailableException(string message)
        : base(message)
    {
    }

    internal DiscordUnavailableException(string message, Exception inner)
        : base(message, inner)
    {
    }
}

/// <summary>The real local transport: Unix domain sockets on Linux/macOS and named pipes on
/// Windows. It tries every advertised slot and fails with one actionable message when Discord is
/// not running.</summary>
internal sealed class DiscordPipeTransport(IPlatformEnvironment environment) : IDiscordTransport
{
    private static readonly TimeSpan AttemptTimeout = TimeSpan.FromMilliseconds(300);

    private Stream? _stream;
    private string? _endpoint;

    public bool IsConnected => _stream is not null;

    public string? Endpoint => _endpoint;

    public async Task ConnectAsync(CancellationToken ct)
    {
        if (_stream is not null)
            return;

        Exception? last = null;
        foreach (var endpoint in DiscordPipeDiscovery.Candidates(environment))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (environment.IsWindows)
                {
                    var pipeName = endpoint.StartsWith(
                        @"\\?\pipe\", StringComparison.Ordinal)
                        ? endpoint[@"\\?\pipe\".Length..]
                        : endpoint;
                    var pipe = new NamedPipeClientStream(
                        ".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                    try
                    {
                        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        timeout.CancelAfter(AttemptTimeout);
                        await pipe.ConnectAsync(AttemptTimeout, timeout.Token).ConfigureAwait(false);
                        _stream = pipe;
                        _endpoint = endpoint;
                        return;
                    }
                    catch
                    {
                        await pipe.DisposeAsync().ConfigureAwait(false);
                        throw;
                    }
                }

                var socket = new Socket(
                    AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(AttemptTimeout);
                    await socket.ConnectAsync(
                        new UnixDomainSocketEndPoint(endpoint), timeout.Token)
                        .ConfigureAwait(false);
                    _stream = new NetworkStream(socket, ownsSocket: true);
                    _endpoint = endpoint;
                    return;
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // This slot did not answer within the attempt budget; try the next one.
            }
            catch (Exception exception) when (exception is
                SocketException or IOException or TimeoutException or UnauthorizedAccessException
                or ArgumentException)
            {
                last = exception;
            }
        }

        throw new DiscordUnavailableException(
            "Discord is not running, or its local Rich Presence pipe is unavailable.",
            last ?? new IOException("No Discord IPC endpoint answered."));
    }

    public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        var stream = _stream ?? throw new DiscordUnavailableException("Discord is not connected.");
        return stream.WriteAsync(data, ct);
    }

    public ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct)
    {
        var stream = _stream ?? throw new DiscordUnavailableException("Discord is not connected.");
        return stream.ReadAsync(buffer, ct);
    }

    public async ValueTask DisposeAsync()
    {
        var stream = _stream;
        _stream = null;
        _endpoint = null;
        if (stream is not null)
            await stream.DisposeAsync().ConfigureAwait(false);
    }
}

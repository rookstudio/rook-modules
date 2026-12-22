using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Re.Accounts;

namespace Re.Accounts.Hytale;

/// <summary>Receives the OAuth loopback callback for one Hytale sign-in. A test implements this to
/// supply a code without opening a browser; the default implementation owns a loopback listener.</summary>
public interface IHytaleAuthorizationReceiver : IAsyncDisposable
{
    /// <summary>The loopback port the redirect URI must use.</summary>
    int Port { get; }

    /// <summary>Starts listening before the browser is opened.</summary>
    Task StartAsync(CancellationToken ct = default);

    /// <summary>Waits for a callback carrying <paramref name="expectedState"/> and returns its code.</summary>
    Task<string> WaitForCodeAsync(string expectedState, CancellationToken ct = default);
}

/// <summary>The default receiver: an HTTP listener bound to <c>127.0.0.1</c> with an ephemeral port.
/// The listener is closed when the wait is cancelled, so a timeout never leaves a socket behind.</summary>
public sealed class LoopbackHytaleAuthorizationReceiver : IHytaleAuthorizationReceiver
{
    /// <summary>The loopback path the provider hands to the authorization server.</summary>
    public const string CallbackPath = "/authorization-callback";

    private HttpListener? _listener;

    /// <inheritdoc />
    public int Port { get; private set; }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var port = FreePort();
        var listener = new HttpListener();
        try
        {
            listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            listener.Start();
        }
        catch
        {
            listener.Close();
            throw;
        }

        _listener = listener;
        Port = port;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task<string> WaitForCodeAsync(string expectedState, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedState);
        var listener = _listener
            ?? throw new AccountProviderException(
                "authorization-failed", "The Hytale callback listener was not started.");

        using var registration = ct.Register(
            static state =>
            {
                try
                {
                    ((HttpListener)state!).Close();
                }
                catch
                {
                    // Closing an already closed listener is harmless.
                }
            },
            listener);

        try
        {
            while (true)
            {
                var context = await listener.GetContextAsync().ConfigureAwait(false);
                var response = context.Response;
                try
                {
                    var request = context.Request;
                    if (!string.Equals(request.Url?.AbsolutePath, CallbackPath, StringComparison.Ordinal))
                    {
                        await RespondAsync(response, 404, "Not found.").ConfigureAwait(false);
                        continue;
                    }

                    var error = request.QueryString["error"];
                    if (!string.IsNullOrWhiteSpace(error))
                    {
                        await RespondAsync(response, 400, "Authorization was not granted.")
                            .ConfigureAwait(false);
                        throw new AccountProviderException(
                            "authorization-failed", "Hytale authorization was not granted.");
                    }

                    var state = request.QueryString["state"];
                    if (!SameState(state, expectedState))
                    {
                        await RespondAsync(response, 400, "Invalid authorization state.")
                            .ConfigureAwait(false);
                        continue;
                    }

                    var code = request.QueryString["code"];
                    if (string.IsNullOrWhiteSpace(code))
                    {
                        await RespondAsync(response, 400, "Authorization code is missing.")
                            .ConfigureAwait(false);
                        continue;
                    }

                    await RespondAsync(response, 200, "Hytale sign-in completed. You can close this window.")
                        .ConfigureAwait(false);
                    return code;
                }
                finally
                {
                    response.Close();
                }
            }
        }
        catch (HttpListenerException exception) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException("The Hytale callback wait was cancelled.", exception, ct);
        }
        catch (ObjectDisposedException exception) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException("The Hytale callback wait was cancelled.", exception, ct);
        }
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        try
        {
            _listener?.Close();
        }
        catch
        {
            // Disposal must not mask the sign-in result.
        }

        _listener = null;
        return ValueTask.CompletedTask;
    }

    private static async Task RespondAsync(HttpListenerResponse response, int status, string message)
    {
        response.StatusCode = status;
        response.ContentType = "text/html; charset=utf-8";
        var body = Encoding.UTF8.GetBytes(
            $"<!doctype html><html><body><p>{WebUtility.HtmlEncode(message)}</p></body></html>");
        response.ContentLength64 = body.Length;
        await response.OutputStream.WriteAsync(body).ConfigureAwait(false);
        response.OutputStream.Close();
    }

    private static bool SameState(string? left, string right)
    {
        if (left is null)
            return false;
        var a = Encoding.UTF8.GetBytes(left);
        var b = Encoding.UTF8.GetBytes(right);
        return CryptographicOperations.FixedTimeEquals(a, b);
    }

    private static int FreePort()
    {
        using var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        var port = ((IPEndPoint)socket.LocalEndpoint).Port;
        socket.Stop();
        return port;
    }
}

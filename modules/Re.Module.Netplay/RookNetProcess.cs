using System.Text.Json;
using Re.Platform;

namespace Re.Module.Netplay;

/// <summary>Locates the `rook-net` sidecar. Development uses ROOK_NET; a packaged module will
/// carry the binary beside the module assembly or under `net/`.</summary>
internal sealed class RookNetBinary(IPlatformEnvironment environment)
{
    internal string Locate()
    {
        var configured = environment.GetEnvironmentVariable("ROOK_NET");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            var path = Path.GetFullPath(configured);
            if (File.Exists(path))
                return path;
            throw new FileNotFoundException(
                $"ROOK_NET points to '{path}', but the file does not exist.", path);
        }

        var names = environment.IsWindows
            ? new[] { "rook-net.exe", "rook-net" }
            : new[] { "rook-net" };
        // A bundled module loads from modules/<id>/; its sidecar sits beside the assembly under
        // net/. AppContext.BaseDirectory is the launcher root, so it is only a development fallback.
        var moduleDirectory = Path.GetDirectoryName(typeof(RookNetBinary).Assembly.Location)
            ?? AppContext.BaseDirectory;
        var roots = new[]
        {
            Path.Combine(moduleDirectory, "net"),
            moduleDirectory,
            Path.Combine(AppContext.BaseDirectory, "net"),
            AppContext.BaseDirectory,
        };
        foreach (var root in roots)
        {
            foreach (var name in names)
            {
                var path = Path.Combine(root, name);
                if (File.Exists(path))
                    return path;
            }
        }

        var pathVariable = environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathVariable))
        {
            foreach (var directory in pathVariable.Split(Path.PathSeparator))
            {
                if (string.IsNullOrWhiteSpace(directory))
                    continue;
                foreach (var name in names)
                {
                    var path = Path.Combine(directory, name);
                    if (File.Exists(path))
                        return path;
                }
            }
        }

        throw new FileNotFoundException(
            "The rook-net sidecar was not found. Set ROOK_NET to its path or place it beside "
            + "the module (or under net/).");
    }
}

/// <summary>The first event a sidecar prints: the host ticket or the guest's local proxy port.</summary>
internal sealed record SidecarReady(
    string? EndpointTicket,
    string? EndpointId,
    int? LocalPort,
    int? UdpLocalPort = null,
    IReadOnlyList<string>? Relays = null,
    int? ControlPort = null,
    bool Admission = false);

/// <summary>The narrow sidecar seam used by the command surface. Tests replace it to exercise
/// cancellation and invalid-adapter paths without starting a real tunnel.</summary>
internal interface IRookNetProcess
{
    Task<(IProcessSession Process, SidecarReady Ready)> HostAsync(
        int? tcpPort,
        int? udpPort,
        string token,
        IReadOnlyList<string> relays,
        string controlToken,
        bool admission,
        TimeSpan lifetime,
        bool watchParent,
        CancellationToken ct);

    /// <summary>Starts a host sidecar with a durable telemetry-file sink that survives the CLI
    /// process. Implementations that do not support the sink pass through to the basic overload.</summary>
    Task<(IProcessSession Process, SidecarReady Ready)> HostAsync(
        int? tcpPort,
        int? udpPort,
        string token,
        IReadOnlyList<string> relays,
        string controlToken,
        bool admission,
        TimeSpan lifetime,
        bool watchParent,
        CancellationToken ct,
        string? telemetryFile) =>
        HostAsync(
            tcpPort, udpPort, token, relays, controlToken, admission, lifetime, watchParent, ct);

    Task<(IProcessSession Process, SidecarReady Ready)> JoinAsync(
        string endpointTicket,
        string token,
        IReadOnlyList<string> relays,
        bool reconnect,
        ushort localPort,
        int? udpLocalPort,
        TimeSpan lifetime,
        bool watchParent,
        CancellationToken ct);

    /// <summary>Starts a join sidecar with a durable telemetry-file sink that survives the CLI
    /// process. Implementations that do not support the sink pass through to the basic overload.</summary>
    Task<(IProcessSession Process, SidecarReady Ready)> JoinAsync(
        string endpointTicket,
        string token,
        IReadOnlyList<string> relays,
        bool reconnect,
        ushort localPort,
        int? udpLocalPort,
        TimeSpan lifetime,
        bool watchParent,
        CancellationToken ct,
        string? telemetryFile) =>
        JoinAsync(
            endpointTicket, token, relays, reconnect, localPort, udpLocalPort, lifetime,
            watchParent, ct);
}

/// <summary>Starts and observes the sidecar through the host-owned process-session seam. The
/// sidecar is a module-owned long-lived process, not a kernel game launch.</summary>
internal sealed class RookNetProcess(
    IProcessSessions sessions,
    RookNetBinary binary,
    IPlatformEnvironment environment) : IRookNetProcess
{
    private static readonly TimeSpan ReadyTimeout = TimeSpan.FromSeconds(20);

    public Task<(IProcessSession Process, SidecarReady Ready)> HostAsync(
        int? tcpPort,
        int? udpPort,
        string token,
        IReadOnlyList<string> relays,
        string controlToken,
        bool admission,
        TimeSpan lifetime,
        bool watchParent,
        CancellationToken ct) =>
        HostAsync(
            tcpPort, udpPort, token, relays, controlToken, admission, lifetime, watchParent, ct,
            telemetryFile: null);

    public async Task<(IProcessSession Process, SidecarReady Ready)> HostAsync(
        int? tcpPort,
        int? udpPort,
        string token,
        IReadOnlyList<string> relays,
        string controlToken,
        bool admission,
        TimeSpan lifetime,
        bool watchParent,
        CancellationToken ct,
        string? telemetryFile)
    {
        var arguments = new List<string> { "host" };
        if (tcpPort is { } tcp)
        {
            arguments.Add("--port");
            arguments.Add(tcp.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        if (udpPort is { } udp)
        {
            arguments.Add("--udp-port");
            arguments.Add(udp.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        arguments.Add("--ttl");
        arguments.Add(Seconds(lifetime));
        AddRelays(arguments, relays);
        if (admission)
            arguments.Add("--admission");
        var process = await StartAsync(
            arguments, token, controlToken, watchParent, telemetryFile, ct)
            .ConfigureAwait(false);
        try
        {
            var ready = await WaitAsync(process, "hosting", ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(ready.EndpointTicket))
                throw new InvalidOperationException("rook-net did not report a host ticket.");
            return (process, ready);
        }
        catch
        {
            // Cancellation while we are waiting for the ready line must not orphan the listener.
            await StopQuietlyAsync(process).ConfigureAwait(false);
            throw;
        }
    }

    public Task<(IProcessSession Process, SidecarReady Ready)> JoinAsync(
        string endpointTicket,
        string token,
        IReadOnlyList<string> relays,
        bool reconnect,
        ushort localPort,
        int? udpLocalPort,
        TimeSpan lifetime,
        bool watchParent,
        CancellationToken ct) =>
        JoinAsync(
            endpointTicket, token, relays, reconnect, localPort, udpLocalPort, lifetime,
            watchParent, ct, telemetryFile: null);

    public async Task<(IProcessSession Process, SidecarReady Ready)> JoinAsync(
        string endpointTicket,
        string token,
        IReadOnlyList<string> relays,
        bool reconnect,
        ushort localPort,
        int? udpLocalPort,
        TimeSpan lifetime,
        bool watchParent,
        CancellationToken ct,
        string? telemetryFile)
    {
        var arguments = new List<string>
        {
            "join", "--ticket", endpointTicket,
            "--local-port", localPort.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--ttl", Seconds(lifetime),
        };
        if (!reconnect)
            arguments.Add("--no-reconnect");
        if (udpLocalPort is { } udp)
        {
            arguments.Add("--udp-local-port");
            arguments.Add(udp.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        AddRelays(arguments, relays);
        var process = await StartAsync(
            arguments, token, null, watchParent, telemetryFile, ct)
            .ConfigureAwait(false);
        try
        {
            var ready = await WaitAsync(process, "joined", ct).ConfigureAwait(false);
            if (ready.LocalPort is null)
                throw new InvalidOperationException("rook-net did not report a local proxy port.");
            return (process, ready);
        }
        catch
        {
            await StopQuietlyAsync(process).ConfigureAwait(false);
            throw;
        }
    }

    private Task<IProcessSession> StartAsync(
        IReadOnlyList<string> arguments,
        string token,
        string? controlToken,
        bool watchParent,
        string? telemetryFile,
        CancellationToken ct)
    {
        var childEnvironment = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["ROOK_NET_TOKEN"] = token,
        };
        if (!string.IsNullOrWhiteSpace(telemetryFile))
        {
            // Background sidecars outlive the one-shot CLI's stdout pump; the sidecar persists its
            // latest stats snapshot here so `party status` keeps reading telemetry after exit.
            childEnvironment["ROOK_NET_STATS_FILE"] = telemetryFile;
        }
        var censor = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [token] = "<netplay-token>",
        };
        if (!string.IsNullOrEmpty(controlToken))
        {
            // The control token authenticates the loopback control socket. It is passed only in the
            // child environment and censored from the captured log; it is never printed.
            childEnvironment["ROOK_NET_CONTROL_TOKEN"] = controlToken;
            censor[controlToken] = "<netplay-control-token>";
        }
        var relayToken = environment.GetEnvironmentVariable("ROOK_NET_RELAY_TOKEN");
        if (!string.IsNullOrWhiteSpace(relayToken))
        {
            // The relay access token is never printed: the sidecar reads it from its environment
            // and the captured log censors it.
            childEnvironment["ROOK_NET_RELAY_TOKEN"] = relayToken;
            censor[relayToken] = "<netplay-relay-token>";
        }
        if (watchParent)
        {
            // A foreground sidecar dies with the CLI. A background sidecar omits this, so the
            // durable process session and its TTL are the only lifetime bounds.
            childEnvironment["ROOK_NET_PARENT_PID"] = Environment.ProcessId.ToString(
                System.Globalization.CultureInfo.InvariantCulture);
        }

        return sessions.StartAsync(
            new ProcessSessionSpec(
                binary.Locate(),
                arguments,
                AppContext.BaseDirectory,
                childEnvironment)
            {
                Censor = censor,
            },
            ct);
    }

    private static void AddRelays(List<string> arguments, IReadOnlyList<string> relays)
    {
        foreach (var relay in relays)
        {
            arguments.Add("--relay");
            arguments.Add(relay);
        }
    }

    private static async Task<SidecarReady> WaitAsync(
        IProcessSession process,
        string expected,
        CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow + ReadyTimeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            var output = await process.ReadOutputAsync(64 * 1024, ct).ConfigureAwait(false);
            if (TryReadEvent(output, expected, out var ready))
                return ready;
            if (process.HasExited)
            {
                var tail = await process.ReadOutputAsync(64 * 1024, CancellationToken.None)
                    .ConfigureAwait(false);
                throw new InvalidOperationException(
                    $"rook-net exited before '{expected}'. {Tail(tail)}");
            }
            await Task.Delay(100, ct).ConfigureAwait(false);
        }
        throw new TimeoutException(
            $"rook-net did not report '{expected}' within {ReadyTimeout.TotalSeconds:0} seconds.");
    }

    private static async Task StopQuietlyAsync(IProcessSession process)
    {
        try
        {
            await process.StopAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Preserve the startup failure that brought us here; cleanup is best-effort.
        }
    }

    private static bool TryReadEvent(string output, string expected, out SidecarReady ready)
    {
        ready = null!;
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Reverse())
        {
            try
            {
                using var document = JsonDocument.Parse(line.Trim());
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object
                    || !root.TryGetProperty("event", out var eventName)
                    || eventName.GetString() != expected)
                {
                    continue;
                }
                ready = new SidecarReady(
                    root.TryGetProperty("ticket", out var ticket) ? ticket.GetString() : null,
                    root.TryGetProperty("endpointId", out var endpoint) ? endpoint.GetString() : null,
                    root.TryGetProperty("localPort", out var port) && port.TryGetInt32(out var value)
                        ? value
                        : null,
                    root.TryGetProperty("udpLocalPort", out var udpPort)
                        && udpPort.TryGetInt32(out var udpValue)
                        ? udpValue
                        : null,
                    ReadRelays(root),
                    root.TryGetProperty("controlPort", out var controlPort)
                        && controlPort.TryGetInt32(out var controlValue)
                        ? controlValue
                        : null,
                    root.TryGetProperty("admission", out var admission)
                        && admission.ValueKind == JsonValueKind.String
                        && admission.GetString() == "prompt");
                return true;
            }
            catch (JsonException)
            {
                // A log line may precede the event; keep scanning.
            }
        }
        return false;
    }

    private static IReadOnlyList<string>? ReadRelays(JsonElement root)
    {
        if (!root.TryGetProperty("relays", out var array)
            || array.ValueKind != JsonValueKind.Array)
        {
            return null;
        }
        var relays = new List<string>();
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } relay)
                relays.Add(relay);
        }
        return relays;
    }

    private static string Seconds(TimeSpan lifetime) =>
        Math.Max(1, (long)Math.Ceiling(lifetime.TotalSeconds))
            .ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static string Tail(string output)
    {
        var text = output.Trim();
        if (text.Length <= 800)
            return text;
        return "..." + text[^800..];
    }
}

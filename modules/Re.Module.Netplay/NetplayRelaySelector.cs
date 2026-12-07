using System.Diagnostics;
using System.IO;
using System.Net.Sockets;

namespace Re.Module.Netplay;

/// <summary>Orders relay candidates by a bounded local TCP reachability probe. Reachable relays
/// are listed by measured latency, then unreachable ones in their original order. The result is a
/// local hint for iroh's relay map, not a promise that iroh will pick the first entry.</summary>
internal static class NetplayRelaySelector
{
    internal static readonly TimeSpan DefaultProbeTimeout = TimeSpan.FromMilliseconds(400);

    internal static Task<IReadOnlyList<string>> OrderAsync(
        IReadOnlyList<string> relays, CancellationToken ct) =>
        OrderAsync(
            relays,
            (host, port, token) => ProbeTcpAsync(host, port, DefaultProbeTimeout, token),
            ct);

    /// <summary>The test seam: <paramref name="probe"/> returns the observed latency or null
    /// when the endpoint is unreachable. Duplicate and invalid URLs are dropped before probing.</summary>
    internal static async Task<IReadOnlyList<string>> OrderAsync(
        IReadOnlyList<string> relays,
        Func<string, int, CancellationToken, Task<TimeSpan?>> probe,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(relays);
        ArgumentNullException.ThrowIfNull(probe);

        var candidates = new List<(string Url, Uri Uri)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var relay in relays)
        {
            if (string.IsNullOrWhiteSpace(relay))
                continue;
            var text = relay.Trim();
            if (!NetplayRelays.TryValidateUrl(text, out _))
                continue;
            if (!seen.Add(text))
                continue;
            candidates.Add((text, new Uri(text, UriKind.Absolute)));
        }
        if (candidates.Count == 0)
            return [];

        var tasks = new Task<TimeSpan?>[candidates.Count];
        for (var index = 0; index < candidates.Count; index++)
        {
            var candidate = candidates[index];
            tasks[index] = ProbeAsync(candidate.Uri.Host, candidate.Uri.Port, probe, ct);
        }
        var latencies = await Task.WhenAll(tasks).ConfigureAwait(false);

        var reachable = new List<(string Url, TimeSpan Latency)>(candidates.Count);
        var unreachable = new List<string>(candidates.Count);
        for (var index = 0; index < candidates.Count; index++)
        {
            if (latencies[index] is { } latency)
                reachable.Add((candidates[index].Url, latency));
            else
                unreachable.Add(candidates[index].Url);
        }
        return reachable
            .OrderBy(item => item.Latency)
            .Select(item => item.Url)
            .Concat(unreachable)
            .ToArray();
    }

    private static async Task<TimeSpan?> ProbeAsync(
        string host,
        int port,
        Func<string, int, CancellationToken, Task<TimeSpan?>> probe,
        CancellationToken ct)
    {
        try
        {
            return await probe(host, port, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is SocketException or IOException)
        {
            return null;
        }
    }

    private static async Task<TimeSpan?> ProbeTcpAsync(
        string host, int port, TimeSpan timeout, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(timeout);
        var stopwatch = Stopwatch.StartNew();
        using var client = new TcpClient();
        try
        {
            await client.ConnectAsync(host, port, linked.Token).ConfigureAwait(false);
            return stopwatch.Elapsed;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
        catch (SocketException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
    }
}

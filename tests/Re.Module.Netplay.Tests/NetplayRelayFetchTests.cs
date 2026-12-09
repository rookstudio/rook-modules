using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using Re.Module.Netplay;

namespace Re.Module.Netplay.Tests;

/// <summary>The registry URL transport is replaced so these tests never touch the public network.
/// They pin the trust rules: a verified fetch is cached, a failed fetch may use a fresh cache, and
/// a tampered, stale or oversized document refuses instead of falling back to invite hints.</summary>
public sealed class NetplayRelayFetchTests
{
    private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;
    private const string Url = "https://registry.example/netplay/relays.json";

    [Fact]
    public async Task SignedFetch_IsAcceptedAndCached()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var cache = new RelayTestFile();
        var bytes = SignedBytes(key, "https://relay.example/");
        var transport = new StubTransport((_, _) => Respond(200, bytes));

        var outcome = await Load(transport, cache.Path, key);

        outcome.Error.Should().BeNull();
        outcome.Relays.Should().ContainSingle().Which.Url.Should().Be("https://relay.example/");
        File.Exists(cache.Path).Should().BeTrue();
        File.ReadAllBytes(cache.Path).Should().Equal(bytes);
    }

    [Fact]
    public async Task FreshCache_IsUsedWhenTheServerIsDown()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var cache = new RelayTestFile();
        var bytes = SignedBytes(key, "https://relay.example/");
        File.WriteAllBytes(cache.Path, bytes);
        File.SetLastWriteTimeUtc(cache.Path, _now.UtcDateTime);
        var transport = new StubTransport(
            (_, _) => throw new HttpRequestException("server down"));

        var outcome = await Load(transport, cache.Path, key);

        outcome.Error.Should().BeNull();
        outcome.Relays.Should().ContainSingle().Which.Url.Should().Be("https://relay.example/");
        transport.Calls.Should().Be(1);
    }

    [Fact]
    public async Task TamperedResponse_IsRefusedAndNotCached()
    {
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var trusted = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var cache = new RelayTestFile();
        var bytes = SignedBytes(signer, "https://relay.example/");
        var transport = new StubTransport((_, _) => Respond(200, bytes));

        var outcome = await Load(transport, cache.Path, trusted);

        outcome.Error.Should().Contain("does not verify");
        outcome.Relays.Should().BeEmpty();
        File.Exists(cache.Path).Should().BeFalse();
    }

    [Fact]
    public async Task TamperedCachedFile_IsRefusedEvenWhenTheServerIsDown()
    {
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var trusted = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var cache = new RelayTestFile();
        File.WriteAllBytes(cache.Path, SignedBytes(signer, "https://relay.example/"));
        File.SetLastWriteTimeUtc(cache.Path, _now.UtcDateTime);
        var transport = new StubTransport(
            (_, _) => throw new HttpRequestException("server down"));

        var outcome = await Load(transport, cache.Path, trusted);

        outcome.Error.Should().Contain("not trusted");
        outcome.Relays.Should().BeEmpty();
    }

    [Fact]
    public async Task ExpiredCachedFile_IsRefused()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var cache = new RelayTestFile();
        File.WriteAllBytes(cache.Path, SignedBytes(key, "https://relay.example/"));
        File.SetLastWriteTimeUtc(
            cache.Path, _now.Subtract(NetplayRelayFetcher.CacheTtl).AddMinutes(-1).UtcDateTime);
        var transport = new StubTransport(
            (_, _) => throw new HttpRequestException("server down"));

        var outcome = await Load(transport, cache.Path, key);

        outcome.Error.Should().Contain("expired");
        outcome.Relays.Should().BeEmpty();
    }

    [Theory]
    [InlineData(500)]
    [InlineData(404)]
    public async Task NonSuccessResponse_IsRefusedAndNotCached(int status)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var cache = new RelayTestFile();
        var transport = new StubTransport(
            (_, _) => Respond(status, SignedBytes(key, "https://relay.example/")));

        var outcome = await Load(transport, cache.Path, key);

        outcome.Error.Should().Contain($"HTTP {status}");
        outcome.Relays.Should().BeEmpty();
        File.Exists(cache.Path).Should().BeFalse();
    }

    [Fact]
    public async Task OversizedResponse_IsRefusedAndNotCached()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var cache = new RelayTestFile();
        var transport = new StubTransport(
            (_, _) => Respond(200, new byte[NetplayRelayFetcher.MaxBytes + 1]));

        var outcome = await Load(transport, cache.Path, key);

        outcome.Error.Should().Contain("between 1 and");
        outcome.Relays.Should().BeEmpty();
        File.Exists(cache.Path).Should().BeFalse();
    }

    [Fact]
    public async Task HttpRedirect_IsFollowedAndVerified()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var cache = new RelayTestFile();
        var bytes = SignedBytes(key, "https://relay.example/");
        var calls = 0;
        var transport = new StubTransport((_, _) => Interlocked.Increment(ref calls) == 1
            ? Task.FromResult(new NetplayRelayHttpResponse(302, null, "/relays.json"))
            : Respond(200, bytes));

        var outcome = await Load(transport, cache.Path, key);

        outcome.Error.Should().BeNull();
        outcome.Relays.Should().ContainSingle().Which.Url.Should().Be("https://relay.example/");
        transport.Calls.Should().Be(2);
    }

    [Fact]
    public async Task RedirectWithCredentials_IsRefusedAndNotCached()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var cache = new RelayTestFile();
        var transport = new StubTransport(
            (_, _) => Task.FromResult(
                new NetplayRelayHttpResponse(302, null, "https://user:pass@relay.example/")));

        var outcome = await Load(transport, cache.Path, key);

        outcome.Error.Should().Contain("redirect");
        outcome.Relays.Should().BeEmpty();
        File.Exists(cache.Path).Should().BeFalse();
    }

    [Fact]
    public async Task LocalFileWinsOverTheConfiguredUrl()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var local = new RelayTestFile();
        using var cache = new RelayTestFile();
        using var revocationCache = new RelayTestFile();
        var localRelay = LocalRelay();
        RelayTestData.WriteDirectory(
            local.Path, _now.AddHours(-1), _now.AddHours(1),
            [new NetplayRelayEntry(localRelay)], key);
        var transport = new StubTransport((_, _) => Respond(200, EmptyRevocationBytes(key)));

        var result = await Resolve(
            directoryPath: local.Path,
            key: key.ExportSubjectPublicKeyInfoPem(),
            url: Url,
            cachePath: cache.Path,
            transport: transport,
            revocationKey: key.ExportSubjectPublicKeyInfoPem(),
            revocationCachePath: revocationCache.Path);

        result.ErrorCode.Should().BeNull();
        result.Relays.Should().Equal(localRelay);
        transport.Calls.Should().Be(1);
    }

    [Fact]
    public async Task ExplicitRelayWinsOverFileAndUrl()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var local = new RelayTestFile();
        using var cache = new RelayTestFile();
        RelayTestData.WriteDirectory(
            local.Path, _now.AddHours(-1), _now.AddHours(1),
            [new NetplayRelayEntry(LocalRelay())], key);
        var transport = new StubTransport(
            (_, _) => Respond(200, SignedBytes(key, "https://remote.example/")));

        var result = await Resolve(
            explicitText: "https://explicit.example/",
            directoryPath: local.Path,
            key: key.ExportSubjectPublicKeyInfoPem(),
            url: Url,
            cachePath: cache.Path,
            transport: transport);

        result.ErrorCode.Should().BeNull();
        result.Relays.Should().Equal("https://explicit.example/");
        transport.Calls.Should().Be(0);
    }

    [Fact]
    public async Task EnvironmentRelayWinsOverFileAndUrl()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var local = new RelayTestFile();
        using var cache = new RelayTestFile();
        RelayTestData.WriteDirectory(
            local.Path, _now.AddHours(-1), _now.AddHours(1),
            [new NetplayRelayEntry(LocalRelay())], key);
        var transport = new StubTransport(
            (_, _) => Respond(200, SignedBytes(key, "https://remote.example/")));

        var result = await Resolve(
            environmentText: "https://env.example/",
            directoryPath: local.Path,
            key: key.ExportSubjectPublicKeyInfoPem(),
            url: Url,
            cachePath: cache.Path,
            transport: transport);

        result.ErrorCode.Should().BeNull();
        result.Relays.Should().Equal("https://env.example/");
        transport.Calls.Should().Be(0);
    }

    [Fact]
    public async Task ConfiguredUrl_SuppliesRelaysWhenNoLocalFileIsSet()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var cache = new RelayTestFile();
        using var revocationCache = new RelayTestFile();
        var relay = LocalRelay();
        var transport = new StubTransport((url, _) => url.AbsoluteUri == Url
            ? Respond(200, SignedBytes(key, relay))
            : Respond(200, EmptyRevocationBytes(key)));

        var result = await Resolve(
            key: key.ExportSubjectPublicKeyInfoPem(),
            url: Url,
            cachePath: cache.Path,
            transport: transport,
            revocationKey: key.ExportSubjectPublicKeyInfoPem(),
            revocationCachePath: revocationCache.Path);

        result.ErrorCode.Should().BeNull();
        result.Relays.Should().Equal(relay);
        File.Exists(cache.Path).Should().BeTrue();
    }

    [Fact]
    public async Task UnreachableUrlWithoutCache_RefusesInsteadOfUsingHints()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var cache = new RelayTestFile();
        var transport = new StubTransport(
            (_, _) => throw new HttpRequestException("server down"));

        var result = await Resolve(
            key: key.ExportSubjectPublicKeyInfoPem(),
            url: Url,
            cachePath: cache.Path,
            transport: transport,
            hints: ["https://hint.example/"]);

        result.ErrorCode.Should().Be(NetplayRelayResolver.DirectoryCode);
        result.Relays.Should().BeEmpty();
    }

    [Fact]
    public async Task InvalidLocalFile_RefusesBeforeTheUrlIsTried()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var local = new RelayTestFile();
        using var cache = new RelayTestFile();
        RelayTestData.WriteDirectory(
            local.Path,
            _now.AddHours(-2),
            _now.AddMinutes(-1),
            [new NetplayRelayEntry(LocalRelay())],
            key);
        var transport = new StubTransport(
            (_, _) => Respond(200, SignedBytes(key, "https://remote.example/")));

        var result = await Resolve(
            directoryPath: local.Path,
            key: key.ExportSubjectPublicKeyInfoPem(),
            url: Url,
            cachePath: cache.Path,
            transport: transport,
            hints: ["https://hint.example/"]);

        result.ErrorCode.Should().Be(NetplayRelayResolver.DirectoryCode);
        result.Relays.Should().BeEmpty();
        transport.Calls.Should().Be(0);
    }

    [Fact]
    public void CacheWrite_ReplacesAFileSymlinkWithoutTouchingItsTarget()
    {
        if (!OperatingSystem.IsLinux())
            return;
        var root = Path.Combine(
            Path.GetTempPath(), "netplay-cache-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var outside = Path.Combine(root, "outside.bin");
            File.WriteAllBytes(outside, [9, 9]);
            var cache = Path.Combine(root, "relays.json");
            File.CreateSymbolicLink(cache, outside);

            NetplayRelayFetcher.TryWriteCache(cache, [1, 2, 3], _now);

            File.ReadAllBytes(outside).Should().Equal(9, 9);
            File.ReadAllBytes(cache).Should().Equal(1, 2, 3);
            new FileInfo(cache).LinkTarget.Should().BeNull();
            Math.Abs((File.GetLastWriteTimeUtc(cache) - _now.UtcDateTime).TotalSeconds)
                .Should().BeLessThan(5);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void CacheWrite_RefusesALinkedDirectoryAndWritesNothingOutside()
    {
        if (!OperatingSystem.IsLinux())
            return;
        var root = Path.Combine(
            Path.GetTempPath(), "netplay-cache-" + Guid.NewGuid().ToString("N"));
        var outside = Path.Combine(root, "outside");
        Directory.CreateDirectory(outside);
        var linked = Path.Combine(root, "cache");
        Directory.CreateSymbolicLink(linked, outside);
        try
        {
            NetplayRelayFetcher.TryWriteCache(
                Path.Combine(linked, "relays.json"), [1, 2, 3], _now);

            Directory.EnumerateFileSystemEntries(outside).Should().BeEmpty();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private Task<NetplayRelayFetcher.NetplayRelayFetchOutcome> Load(
        INetplayRelayHttpTransport transport,
        string cachePath,
        ECDsa key) =>
        new NetplayRelayFetcher(transport).LoadAsync(
            Url,
            key.ExportSubjectPublicKeyInfoPem(),
            allowUnsigned: false,
            cachePath,
            environment: null,
            _now,
            CancellationToken.None);

    private Task<NetplayRelayResolution> Resolve(
        string? explicitText = null,
        string? environmentText = null,
        string? directoryPath = null,
        string? key = null,
        string? url = null,
        string? cachePath = null,
        INetplayRelayHttpTransport? transport = null,
        IReadOnlyList<string>? hints = null,
        string? revocationKey = null,
        string? revocationCachePath = null) =>
        NetplayRelayResolver.ResolveAsync(
            explicitText,
            environmentText,
            directoryPath,
            key,
            false,
            hints,
            _now,
            CancellationToken.None,
            url,
            cachePath,
            transport,
            environment: null,
            revocationKey: revocationKey,
            revocationCachePath: revocationCachePath);

    private byte[] EmptyRevocationBytes(ECDsa key) =>
        Encoding.UTF8.GetBytes(RelayTestData.RevocationsJson(
            _now.AddHours(-1), _now.AddHours(1), [], key));

    private byte[] SignedBytes(ECDsa key, params string[] relays) =>
        Encoding.UTF8.GetBytes(RelayTestData.DirectoryJson(
            _now.AddHours(-1),
            _now.AddHours(1),
            relays.Select(relay => new NetplayRelayEntry(relay)).ToArray(),
            key));

    private static Task<NetplayRelayHttpResponse> Respond(int status, byte[] body) =>
        Task.FromResult(new NetplayRelayHttpResponse(status, body));

    private static string LocalRelay() => $"http://127.0.0.1:{ClosedPort()}/";

    private static int ClosedPort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    private sealed class StubTransport(
        Func<Uri, CancellationToken, Task<NetplayRelayHttpResponse>> send)
        : INetplayRelayHttpTransport
    {
        public int Calls { get; private set; }

        public Task<NetplayRelayHttpResponse> SendAsync(Uri url, CancellationToken ct)
        {
            Calls++;
            return send(url, ct);
        }
    }
}

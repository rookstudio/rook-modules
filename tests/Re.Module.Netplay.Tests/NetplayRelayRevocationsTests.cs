using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using Re.Module.Netplay;

namespace Re.Module.Netplay.Tests;

/// <summary>Relay revocations are a configured security control: a signed document filters the
/// directory before measurement, and a revocation source that cannot be verified refuses instead
/// of silently keeping a revoked relay. These tests use generated keys and stub transports only.</summary>
public sealed class NetplayRelayRevocationsTests
{
    private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;
    private const string DirectoryUrl = "https://registry.example/netplay/relays.json";
    private const string DerivedUrl = "https://registry.example/netplay/relay-revocations.json";

    [Fact]
    public async Task SignedRevocations_RemoveTheRevokedRelayFromTheLocalDirectory()
    {
        using var directoryKey = NewKey();
        using var revocationKey = NewKey();
        using var directory = new RelayTestFile();
        using var revocations = new RelayTestFile();
        var kept = LocalRelay();
        var revoked = LocalRelay();
        WriteDirectory(directory, directoryKey, revoked, kept);
        WriteRevocations(revocations, revocationKey, revoked);

        var result = await Resolve(
            directoryPath: directory.Path,
            directoryKey: directoryKey.ExportSubjectPublicKeyInfoPem(),
            revocationPath: revocations.Path,
            revocationKey: revocationKey.ExportSubjectPublicKeyInfoPem());

        result.ErrorCode.Should().BeNull(result.Error);
        result.Relays.Should().Equal(kept);
    }

    [Fact]
    public async Task SignedRevocations_RemoveTheRevokedRelayFromTheRemoteDirectory()
    {
        using var directoryKey = NewKey();
        using var revocationKey = NewKey();
        using var directoryCache = new RelayTestFile();
        using var revocationCache = new RelayTestFile();
        var kept = LocalRelay();
        var revoked = LocalRelay();
        var transport = new StubTransport((url, _) =>
            url.AbsoluteUri == DirectoryUrl
                ? Respond(200, DirectoryBytes(directoryKey, revoked, kept))
                : Respond(200, RevocationBytes(revocationKey, revoked)));

        var result = await Resolve(
            directoryKey: directoryKey.ExportSubjectPublicKeyInfoPem(),
            url: DirectoryUrl,
            cachePath: directoryCache.Path,
            transport: transport,
            revocationUrl: DerivedUrl,
            revocationKey: revocationKey.ExportSubjectPublicKeyInfoPem(),
            revocationCachePath: revocationCache.Path);

        result.ErrorCode.Should().BeNull(result.Error);
        result.Relays.Should().Equal(kept);
    }

    [Fact]
    public async Task AllRelaysRevoked_FallsThroughToInviteHints()
    {
        using var directoryKey = NewKey();
        using var revocationKey = NewKey();
        using var directory = new RelayTestFile();
        using var revocations = new RelayTestFile();
        var revoked = LocalRelay();
        var hint = LocalRelay();
        WriteDirectory(directory, directoryKey, revoked);
        WriteRevocations(revocations, revocationKey, revoked);

        var result = await Resolve(
            directoryPath: directory.Path,
            directoryKey: directoryKey.ExportSubjectPublicKeyInfoPem(),
            hints: [hint],
            revocationPath: revocations.Path,
            revocationKey: revocationKey.ExportSubjectPublicKeyInfoPem());

        result.ErrorCode.Should().BeNull(result.Error);
        result.Relays.Should().Equal(hint);
    }

    [Fact]
    public async Task ExpiredRevocations_AreRefused()
    {
        using var directoryKey = NewKey();
        using var revocationKey = NewKey();
        using var directory = new RelayTestFile();
        using var revocations = new RelayTestFile();
        var relay = LocalRelay();
        WriteDirectory(directory, directoryKey, relay);
        RelayTestData.WriteRevocations(
            revocations.Path,
            _now.AddHours(-2),
            _now.AddMinutes(-1),
            [relay],
            revocationKey);

        var result = await Resolve(
            directoryPath: directory.Path,
            directoryKey: directoryKey.ExportSubjectPublicKeyInfoPem(),
            revocationPath: revocations.Path,
            revocationKey: revocationKey.ExportSubjectPublicKeyInfoPem(),
            hints: [LocalRelay()]);

        result.ErrorCode.Should().Be(NetplayRelayResolver.RevocationsCode);
        result.Relays.Should().BeEmpty();
        result.Error.Should().Contain("expired");
    }

    [Fact]
    public async Task TamperedRevocations_AreRefused()
    {
        using var directoryKey = NewKey();
        using var revocationKey = NewKey();
        using var directory = new RelayTestFile();
        using var revocations = new RelayTestFile();
        var relay = LocalRelay();
        WriteDirectory(directory, directoryKey, relay);
        RelayTestData.WriteRevocations(
            revocations.Path,
            _now.AddHours(-1),
            _now.AddHours(1),
            [relay],
            revocationKey,
            signedRevoked: []);

        var result = await Resolve(
            directoryPath: directory.Path,
            directoryKey: directoryKey.ExportSubjectPublicKeyInfoPem(),
            revocationPath: revocations.Path,
            revocationKey: revocationKey.ExportSubjectPublicKeyInfoPem());

        result.ErrorCode.Should().Be(NetplayRelayResolver.RevocationsCode);
        result.Relays.Should().BeEmpty();
        result.Error.Should().Contain("does not verify");
    }

    [Fact]
    public async Task SignatureFromAnotherKey_IsRefused()
    {
        using var directoryKey = NewKey();
        using var signer = NewKey();
        using var trusted = NewKey();
        using var directory = new RelayTestFile();
        using var revocations = new RelayTestFile();
        var relay = LocalRelay();
        WriteDirectory(directory, directoryKey, relay);
        WriteRevocations(revocations, signer, relay);

        var result = await Resolve(
            directoryPath: directory.Path,
            directoryKey: directoryKey.ExportSubjectPublicKeyInfoPem(),
            revocationPath: revocations.Path,
            revocationKey: trusted.ExportSubjectPublicKeyInfoPem());

        result.ErrorCode.Should().Be(NetplayRelayResolver.RevocationsCode);
        result.Relays.Should().BeEmpty();
        result.Error.Should().Contain("does not verify");
    }

    [Fact]
    public async Task DirectoryKey_DoesNotTrustRevocations()
    {
        using var directoryKey = NewKey();
        using var revocationKey = NewKey();
        using var directory = new RelayTestFile();
        using var revocations = new RelayTestFile();
        var relay = LocalRelay();
        WriteDirectory(directory, directoryKey, relay);
        WriteRevocations(revocations, revocationKey, relay);

        var result = await Resolve(
            directoryPath: directory.Path,
            directoryKey: directoryKey.ExportSubjectPublicKeyInfoPem(),
            revocationPath: revocations.Path);

        result.ErrorCode.Should().Be(NetplayRelayResolver.RevocationsCode);
        result.Relays.Should().BeEmpty();
        result.Error.Should().Contain("does not verify");
    }

    [Fact]
    public async Task SignedRevocations_AreAcceptedForAnEmptyList()
    {
        using var directoryKey = NewKey();
        using var revocationKey = NewKey();
        using var directory = new RelayTestFile();
        using var revocations = new RelayTestFile();
        var first = LocalRelay();
        var second = LocalRelay();
        WriteDirectory(directory, directoryKey, first, second);
        WriteRevocations(revocations, revocationKey);

        var result = await Resolve(
            directoryPath: directory.Path,
            directoryKey: directoryKey.ExportSubjectPublicKeyInfoPem(),
            revocationPath: revocations.Path,
            revocationKey: revocationKey.ExportSubjectPublicKeyInfoPem());

        result.ErrorCode.Should().BeNull(result.Error);
        result.Relays.Should().Equal(first, second);
    }

    [Fact]
    public async Task UnsignedRevocations_AreRefusedEvenWithTheDirectoryDevelopmentOptIn()
    {
        using var directoryKey = NewKey();
        using var directory = new RelayTestFile();
        using var revocations = new RelayTestFile();
        var relay = LocalRelay();
        WriteDirectory(directory, directoryKey, relay);
        RelayTestData.WriteRevocations(
            revocations.Path, _now.AddHours(-1), _now.AddHours(1), [relay], signingKey: null);

        var result = await Resolve(
            directoryPath: directory.Path,
            directoryKey: directoryKey.ExportSubjectPublicKeyInfoPem(),
            allowUnsigned: true,
            revocationPath: revocations.Path);

        result.ErrorCode.Should().Be(NetplayRelayResolver.RevocationsCode);
        result.Relays.Should().BeEmpty();
        result.Error.Should().Contain("not signed");
    }

    [Fact]
    public async Task NoRevocationSource_KeepsEveryDirectoryRelay()
    {
        using var directoryKey = NewKey();
        using var directory = new RelayTestFile();
        var first = LocalRelay();
        var second = LocalRelay();
        WriteDirectory(directory, directoryKey, first, second);

        var result = await Resolve(
            directoryPath: directory.Path,
            directoryKey: directoryKey.ExportSubjectPublicKeyInfoPem());

        result.ErrorCode.Should().BeNull(result.Error);
        result.Relays.Should().Equal(first, second);
    }

    [Fact]
    public async Task DerivedSiblingUrl_IsFetched()
    {
        using var directoryKey = NewKey();
        using var revocationKey = NewKey();
        using var directoryCache = new RelayTestFile();
        using var revocationCache = new RelayTestFile();
        var kept = LocalRelay();
        var revoked = LocalRelay();
        var seen = new List<string>();
        var transport = new StubTransport((url, _) =>
        {
            seen.Add(url.AbsoluteUri);
            return url.AbsoluteUri == DerivedUrl
                ? Respond(200, RevocationBytes(revocationKey, revoked))
                : Respond(200, DirectoryBytes(directoryKey, revoked, kept));
        });

        var result = await Resolve(
            directoryKey: directoryKey.ExportSubjectPublicKeyInfoPem(),
            url: DirectoryUrl,
            cachePath: directoryCache.Path,
            transport: transport,
            revocationKey: revocationKey.ExportSubjectPublicKeyInfoPem(),
            revocationCachePath: revocationCache.Path);

        result.ErrorCode.Should().BeNull(result.Error);
        result.Relays.Should().Equal(kept);
        seen.Should().Contain(DerivedUrl);
    }

    [Fact]
    public async Task FetchFailure_UsesAFreshRevocationCache()
    {
        using var directoryKey = NewKey();
        using var revocationKey = NewKey();
        using var directory = new RelayTestFile();
        using var cache = new RelayTestFile();
        var kept = LocalRelay();
        var revoked = LocalRelay();
        WriteDirectory(directory, directoryKey, revoked, kept);
        var bytes = RevocationBytes(revocationKey, revoked);
        File.WriteAllBytes(cache.Path, bytes);
        File.SetLastWriteTimeUtc(cache.Path, _now.UtcDateTime);
        var transport = new StubTransport(
            (_, _) => throw new HttpRequestException("server down"));

        var result = await Resolve(
            directoryPath: directory.Path,
            directoryKey: directoryKey.ExportSubjectPublicKeyInfoPem(),
            transport: transport,
            revocationUrl: DerivedUrl,
            revocationKey: revocationKey.ExportSubjectPublicKeyInfoPem(),
            revocationCachePath: cache.Path);

        result.ErrorCode.Should().BeNull(result.Error);
        result.Relays.Should().Equal(kept);
        transport.Calls.Should().Be(1);
    }

    [Fact]
    public async Task FetchFailureWithoutACache_FailsClosed()
    {
        using var directoryKey = NewKey();
        using var revocationKey = NewKey();
        using var directory = new RelayTestFile();
        using var cache = new RelayTestFile();
        WriteDirectory(directory, directoryKey, LocalRelay());
        var transport = new StubTransport(
            (_, _) => throw new HttpRequestException("server down"));

        var result = await Resolve(
            directoryPath: directory.Path,
            directoryKey: directoryKey.ExportSubjectPublicKeyInfoPem(),
            transport: transport,
            revocationUrl: DerivedUrl,
            revocationKey: revocationKey.ExportSubjectPublicKeyInfoPem(),
            revocationCachePath: cache.Path,
            hints: [LocalRelay()]);

        result.ErrorCode.Should().Be(NetplayRelayResolver.RevocationsCode);
        result.Relays.Should().BeEmpty();
    }

    [Fact]
    public async Task FetchFailureWithAStaleCache_FailsClosed()
    {
        using var directoryKey = NewKey();
        using var revocationKey = NewKey();
        using var directory = new RelayTestFile();
        using var cache = new RelayTestFile();
        var relay = LocalRelay();
        WriteDirectory(directory, directoryKey, relay);
        File.WriteAllBytes(cache.Path, RevocationBytes(revocationKey, relay));
        File.SetLastWriteTimeUtc(
            cache.Path,
            _now.Subtract(NetplayRelayFetcher.CacheTtl).AddMinutes(-1).UtcDateTime);
        var transport = new StubTransport(
            (_, _) => throw new HttpRequestException("server down"));

        var result = await Resolve(
            directoryPath: directory.Path,
            directoryKey: directoryKey.ExportSubjectPublicKeyInfoPem(),
            transport: transport,
            revocationUrl: DerivedUrl,
            revocationKey: revocationKey.ExportSubjectPublicKeyInfoPem(),
            revocationCachePath: cache.Path);

        result.ErrorCode.Should().Be(NetplayRelayResolver.RevocationsCode);
        result.Relays.Should().BeEmpty();
        result.Error.Should().Contain("expired");
    }

    [Fact]
    public async Task InvalidLocalRevocations_RefuseBeforeTheDirectoryUrlIsUsed()
    {
        using var directoryKey = NewKey();
        using var revocationKey = NewKey();
        using var revocations = new RelayTestFile();
        RelayTestData.WriteRevocations(
            revocations.Path,
            _now.AddHours(-2),
            _now.AddMinutes(-1),
            [LocalRelay()],
            revocationKey);
        var transport = new StubTransport(
            (_, _) => Respond(200, DirectoryBytes(directoryKey, LocalRelay())));

        var result = await Resolve(
            directoryKey: directoryKey.ExportSubjectPublicKeyInfoPem(),
            url: DirectoryUrl,
            transport: transport,
            revocationPath: revocations.Path,
            revocationKey: revocationKey.ExportSubjectPublicKeyInfoPem());

        result.ErrorCode.Should().Be(NetplayRelayResolver.RevocationsCode);
        result.Relays.Should().BeEmpty();
        transport.Calls.Should().Be(0);
    }

    [Fact]
    public async Task RevokedUrlsMatchTheDirectoryExactly()
    {
        using var directoryKey = NewKey();
        using var revocationKey = NewKey();
        using var directory = new RelayTestFile();
        using var revocations = new RelayTestFile();
        var relay = LocalRelay();
        var withoutSlash = relay.TrimEnd('/');
        WriteDirectory(directory, directoryKey, relay);
        WriteRevocations(revocations, revocationKey, withoutSlash);

        var result = await Resolve(
            directoryPath: directory.Path,
            directoryKey: directoryKey.ExportSubjectPublicKeyInfoPem(),
            revocationPath: revocations.Path,
            revocationKey: revocationKey.ExportSubjectPublicKeyInfoPem());

        result.ErrorCode.Should().BeNull(result.Error);
        result.Relays.Should().Equal(relay);
    }

    [Fact]
    public void DuplicateRevokedUrls_AreRefused()
    {
        using var key = NewKey();
        using var file = new RelayTestFile();
        WriteRevocations(file, key, "https://a.example/", "https://a.example/");

        var loaded = NetplayRelayRevocations.TryLoad(
            file.Path, key.ExportSubjectPublicKeyInfoPem(), _now, out _, out var error);

        loaded.Should().BeFalse();
        error.Should().Contain("duplicate");
    }

    [Fact]
    public void MoreThanTheRevocationLimit_IsRefused()
    {
        using var key = NewKey();
        using var file = new RelayTestFile();
        var urls = Enumerable.Range(0, NetplayRelayRevocations.MaxRevoked + 1)
            .Select(index => $"https://relay{index}.example/")
            .ToArray();
        WriteRevocations(file, key, urls);

        var loaded = NetplayRelayRevocations.TryLoad(
            file.Path, key.ExportSubjectPublicKeyInfoPem(), _now, out _, out var error);

        loaded.Should().BeFalse();
        error.Should().Contain("at most");
    }

    [Fact]
    public void InvalidRevokedUrl_IsRefused()
    {
        using var key = NewKey();
        using var file = new RelayTestFile();
        WriteRevocations(file, key, "ftp://relay.example/");

        var loaded = NetplayRelayRevocations.TryLoad(
            file.Path, key.ExportSubjectPublicKeyInfoPem(), _now, out _, out var error);

        loaded.Should().BeFalse();
        error.Should().Contain("absolute http or https");
    }

    private Task<NetplayRelayResolution> Resolve(
        string? explicitText = null,
        string? environmentText = null,
        string? directoryPath = null,
        string? directoryKey = null,
        bool allowUnsigned = false,
        IReadOnlyList<string>? hints = null,
        string? url = null,
        string? cachePath = null,
        INetplayRelayHttpTransport? transport = null,
        string? revocationPath = null,
        string? revocationKey = null,
        string? revocationUrl = null,
        string? revocationCachePath = null) =>
        NetplayRelayResolver.ResolveAsync(
            explicitText,
            environmentText,
            directoryPath,
            directoryKey,
            allowUnsigned,
            hints,
            _now,
            CancellationToken.None,
            url,
            cachePath,
            transport,
            environment: null,
            revocationPath: revocationPath,
            revocationKey: revocationKey,
            revocationUrl: revocationUrl,
            revocationCachePath: revocationCachePath);

    private void WriteDirectory(RelayTestFile file, ECDsa key, params string[] relays) =>
        RelayTestData.WriteDirectory(
            file.Path,
            _now.AddHours(-1),
            _now.AddHours(1),
            relays.Select(relay => new NetplayRelayEntry(relay)).ToArray(),
            key);

    private void WriteRevocations(RelayTestFile file, ECDsa key, params string[] revoked) =>
        RelayTestData.WriteRevocations(
            file.Path, _now.AddHours(-1), _now.AddHours(1), revoked, key);

    private byte[] DirectoryBytes(ECDsa key, params string[] relays) =>
        Encoding.UTF8.GetBytes(RelayTestData.DirectoryJson(
            _now.AddHours(-1),
            _now.AddHours(1),
            relays.Select(relay => new NetplayRelayEntry(relay)).ToArray(),
            key));

    private byte[] RevocationBytes(ECDsa key, params string[] revoked) =>
        Encoding.UTF8.GetBytes(RelayTestData.RevocationsJson(
            _now.AddHours(-1), _now.AddHours(1), revoked, key));

    private static ECDsa NewKey() => ECDsa.Create(ECCurve.NamedCurves.nistP256);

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

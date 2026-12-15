using System.Globalization;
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
    public async Task HintsOnly_AreFilteredByVerifiedRevocations()
    {
        using var revocationKey = NewKey();
        using var revocations = new RelayTestFile();
        var revoked = LocalRelay();
        var kept = LocalRelay();
        WriteRevocations(revocations, revocationKey, revoked);

        var result = await Resolve(
            hints: [revoked, kept],
            revocationPath: revocations.Path,
            revocationKey: revocationKey.ExportSubjectPublicKeyInfoPem());

        result.ErrorCode.Should().BeNull(result.Error);
        result.Relays.Should().Equal(kept);
    }

    [Fact]
    public async Task AllDirectoryRelaysRevoked_RemovesRevokedHintsToo()
    {
        using var directoryKey = NewKey();
        using var revocationKey = NewKey();
        using var directory = new RelayTestFile();
        using var revocations = new RelayTestFile();
        var directoryRelay = LocalRelay();
        var revokedHint = LocalRelay();
        var keptHint = LocalRelay();
        WriteDirectory(directory, directoryKey, directoryRelay);
        WriteRevocations(revocations, revocationKey, directoryRelay, revokedHint);

        var result = await Resolve(
            directoryPath: directory.Path,
            directoryKey: directoryKey.ExportSubjectPublicKeyInfoPem(),
            hints: [revokedHint, keptHint],
            revocationPath: revocations.Path,
            revocationKey: revocationKey.ExportSubjectPublicKeyInfoPem());

        result.ErrorCode.Should().BeNull(result.Error);
        result.Relays.Should().Equal(keptHint);
    }

    [Fact]
    public async Task InvalidRevocations_RefuseEvenWhenOnlyHintsRemain()
    {
        using var revocationKey = NewKey();
        using var revocations = new RelayTestFile();
        RelayTestData.WriteRevocations(
            revocations.Path,
            _now.AddHours(-2),
            _now.AddMinutes(-1),
            [LocalRelay()],
            revocationKey);

        var result = await Resolve(
            hints: [LocalRelay()],
            revocationPath: revocations.Path,
            revocationKey: revocationKey.ExportSubjectPublicKeyInfoPem());

        result.ErrorCode.Should().Be(NetplayRelayResolver.RevocationsCode);
        result.Relays.Should().BeEmpty();
        result.Error.Should().Contain("expired");
    }

    [Fact]
    public async Task UnreachableRevocationUrl_RefusesEvenWhenOnlyHintsRemain()
    {
        using var revocationKey = NewKey();
        using var cache = new RelayTestFile();
        var transport = new StubTransport(
            (_, _) => throw new HttpRequestException("server down"));

        var result = await Resolve(
            hints: [LocalRelay()],
            transport: transport,
            revocationUrl: DerivedUrl,
            revocationKey: revocationKey.ExportSubjectPublicKeyInfoPem(),
            revocationCachePath: cache.Path);

        result.ErrorCode.Should().Be(NetplayRelayResolver.RevocationsCode);
        result.Relays.Should().BeEmpty();
        transport.Calls.Should().Be(1);
    }

    [Fact]
    public async Task ExplicitRelayOverridesInvalidRevocations()
    {
        using var revocationKey = NewKey();
        using var revocations = new RelayTestFile();
        RelayTestData.WriteRevocations(
            revocations.Path,
            _now.AddHours(-2),
            _now.AddMinutes(-1),
            [LocalRelay()],
            revocationKey);

        var result = await Resolve(
            explicitText: "https://explicit.example/",
            hints: ["https://hint.example/"],
            revocationPath: revocations.Path,
            revocationKey: revocationKey.ExportSubjectPublicKeyInfoPem());

        result.ErrorCode.Should().BeNull(result.Error);
        result.Relays.Should().Equal("https://explicit.example/");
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
    public async Task RevokedUrlsMatchCanonicallyIgnoringAnEmptyPath()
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
        result.Relays.Should().BeEmpty();
    }

    [Theory]
    [InlineData("https://Relay.Example/", "https://relay.example/")]
    [InlineData("https://relay.example:443/", "https://relay.example/")]
    [InlineData("http://relay.example:80/", "http://relay.example/")]
    [InlineData("https://relay.example/path?Q=1", "https://RELAY.example:443/path?Q=1")]
    public async Task RevokedUrlsMatchCanonicallyAcrossCaseAndDefaultPorts(
        string directoryUrl,
        string revokedUrl)
    {
        using var directoryKey = NewKey();
        using var revocationKey = NewKey();
        using var directory = new RelayTestFile();
        using var revocations = new RelayTestFile();
        WriteDirectory(directory, directoryKey, directoryUrl);
        WriteRevocations(revocations, revocationKey, revokedUrl);

        var result = await Resolve(
            directoryPath: directory.Path,
            directoryKey: directoryKey.ExportSubjectPublicKeyInfoPem(),
            revocationPath: revocations.Path,
            revocationKey: revocationKey.ExportSubjectPublicKeyInfoPem());

        result.ErrorCode.Should().BeNull(result.Error);
        result.Relays.Should().BeEmpty();
    }

    [Fact]
    public async Task KeptDirectoryRelay_KeepsItsOriginalUrlString()
    {
        using var directoryKey = NewKey();
        using var revocationKey = NewKey();
        using var directory = new RelayTestFile();
        using var revocations = new RelayTestFile();
        var port = ClosedPort();
        var original = $"HTTP://127.0.0.1:{port}/";
        var other = $"http://127.0.0.1:{ClosedPort()}/";
        WriteDirectory(directory, directoryKey, original);
        WriteRevocations(revocations, revocationKey, other);

        var result = await Resolve(
            directoryPath: directory.Path,
            directoryKey: directoryKey.ExportSubjectPublicKeyInfoPem(),
            revocationPath: revocations.Path,
            revocationKey: revocationKey.ExportSubjectPublicKeyInfoPem());

        result.ErrorCode.Should().BeNull(result.Error);
        result.Relays.Should().Equal(original);
    }

    [Fact]
    public async Task OlderSignedRevocations_AreRefusedAgainstTheWatermark()
    {
        using var key = NewKey();
        using var cache = new RelayTestFile();
        var newerIssued = _now.AddMinutes(-10);
        var olderIssued = _now.AddMinutes(-30);
        var newer = RevocationBytes(key, newerIssued, LocalRelay());
        var older = RevocationBytes(key, olderIssued, LocalRelay());
        var first = await LoadRevocations(
            new StubTransport((_, _) => Respond(200, newer)), cache.Path, key);
        first.Error.Should().BeNull(first.Error);
        File.Exists(NetplayRevocationsFetcher.WatermarkPath(cache.Path)).Should().BeTrue();

        var second = await LoadRevocations(
            new StubTransport((_, _) => Respond(200, older)), cache.Path, key);

        second.Error.Should().Contain("watermark");
        second.Revoked.Should().BeNull();
        File.ReadAllBytes(cache.Path).Should().Equal(newer);
    }

    [Fact]
    public async Task RolledBackFreshCachedRevocations_AreRefusedAgainstTheWatermark()
    {
        using var key = NewKey();
        using var cache = new RelayTestFile();
        var newerIssued = _now.AddMinutes(-10);
        var olderIssued = _now.AddMinutes(-30);
        var newer = RevocationBytes(key, newerIssued, LocalRelay());
        var older = RevocationBytes(key, olderIssued, LocalRelay());
        var first = await LoadRevocations(
            new StubTransport((_, _) => Respond(200, newer)), cache.Path, key);
        first.Error.Should().BeNull(first.Error);

        File.WriteAllBytes(cache.Path, older);
        File.SetLastWriteTimeUtc(cache.Path, _now.UtcDateTime);
        var transport = new StubTransport(
            (_, _) => throw new HttpRequestException("server down"));

        var outcome = await LoadRevocations(transport, cache.Path, key);

        outcome.Error.Should().Contain("watermark");
        outcome.Revoked.Should().BeNull();
    }

    [Fact]
    public async Task NewerSignedRevocations_AdvanceTheWatermark()
    {
        using var key = NewKey();
        using var cache = new RelayTestFile();
        var olderIssued = _now.AddMinutes(-30);
        var newerIssued = _now.AddMinutes(-10);
        var olderRelay = LocalRelay();
        var newerRelay = LocalRelay();
        var first = await LoadRevocations(
            new StubTransport((_, _) => Respond(200, RevocationBytes(key, olderIssued, olderRelay))),
            cache.Path,
            key);
        first.Error.Should().BeNull(first.Error);
        File.ReadAllText(NetplayRevocationsFetcher.WatermarkPath(cache.Path))
            .Trim()
            .Should()
            .Be(olderIssued.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));

        var second = await LoadRevocations(
            new StubTransport((_, _) => Respond(200, RevocationBytes(key, newerIssued, newerRelay))),
            cache.Path,
            key);

        second.Error.Should().BeNull(second.Error);
        second.Revoked.Should().Contain(newerRelay).And.NotContain(olderRelay);
        File.ReadAllText(NetplayRevocationsFetcher.WatermarkPath(cache.Path))
            .Trim()
            .Should()
            .Be(newerIssued.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task FreshCachedRevocations_AdvanceTheWatermark()
    {
        using var key = NewKey();
        using var cache = new RelayTestFile();
        var issuedAt = _now.AddMinutes(-10);
        var relay = LocalRelay();
        File.WriteAllBytes(cache.Path, RevocationBytes(key, issuedAt, relay));
        File.SetLastWriteTimeUtc(cache.Path, _now.UtcDateTime);
        var transport = new StubTransport(
            (_, _) => throw new HttpRequestException("server down"));

        var outcome = await LoadRevocations(transport, cache.Path, key);

        outcome.Error.Should().BeNull(outcome.Error);
        outcome.Revoked.Should().ContainSingle().Which.Should().Be(relay);
        File.ReadAllText(NetplayRevocationsFetcher.WatermarkPath(cache.Path))
            .Trim()
            .Should()
            .Be(issuedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
    }

    [Fact]
    public void SignedRevocations_ExposeIssuedAt()
    {
        using var key = NewKey();
        using var file = new RelayTestFile();
        var issuedAt = _now.AddMinutes(-15);
        var relay = LocalRelay();
        RelayTestData.WriteRevocations(file.Path, issuedAt, _now.AddHours(1), [relay], key);

        var loaded = NetplayRelayRevocations.TryLoad(
            file.Path,
            key.ExportSubjectPublicKeyInfoPem(),
            _now,
            out var revoked,
            out var parsedIssuedAt,
            out var error);

        loaded.Should().BeTrue(error);
        revoked.Should().Contain(relay);
        parsedIssuedAt.Should().Be(issuedAt.ToUniversalTime());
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
        RevocationBytes(key, _now.AddHours(-1), revoked);

    private byte[] RevocationBytes(ECDsa key, DateTimeOffset issuedAt, params string[] revoked) =>
        Encoding.UTF8.GetBytes(RelayTestData.RevocationsJson(
            issuedAt, _now.AddHours(1), revoked, key));

    private Task<NetplayRevocationsFetcher.NetplayRevocationFetchOutcome> LoadRevocations(
        INetplayRelayHttpTransport transport,
        string cachePath,
        ECDsa key) =>
        new NetplayRevocationsFetcher(transport).LoadAsync(
            DerivedUrl,
            key.ExportSubjectPublicKeyInfoPem(),
            cachePath,
            environment: null,
            _now,
            CancellationToken.None);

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

using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using FluentAssertions;
using Re.Module.Netplay;

namespace Re.Module.Netplay.Tests;

public sealed class NetplayRelayDirectoryTests
{
    private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;

    [Fact]
    public void SignedDirectory_LoadsRelaysInFileOrder()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var file = new RelayTestFile();
        var entries = new[]
        {
            new NetplayRelayEntry("https://a.example/", "eu-west", "ops@a.example"),
            new NetplayRelayEntry("http://b.example:8080/"),
        };
        RelayTestData.WriteDirectory(
            file.Path, _now.AddHours(-1), _now.AddHours(1), entries, key);

        var loaded = NetplayRelayDirectory.TryLoad(
            file.Path,
            key.ExportSubjectPublicKeyInfoPem(),
            allowUnsigned: false,
            _now,
            out var relays,
            out var error);

        loaded.Should().BeTrue(error);
        relays.Should().Equal(entries);
    }

    [Fact]
    public void SignedDirectory_LoadsTheKeyFromAFile()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var directory = new RelayTestFile();
        using var keyFile = new RelayTestFile();
        var entry = new NetplayRelayEntry("https://relay.example/");
        RelayTestData.WriteDirectory(
            directory.Path, _now.AddHours(-1), _now.AddHours(1), [entry], key);
        File.WriteAllText(keyFile.Path, key.ExportSubjectPublicKeyInfoPem());

        var loaded = NetplayRelayDirectory.TryLoad(
            directory.Path, keyFile.Path, allowUnsigned: false, _now, out var relays, out var error);

        loaded.Should().BeTrue(error);
        relays.Should().Equal(entry);
    }

    [Fact]
    public void ExpiredDirectory_IsRefused()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var file = new RelayTestFile();
        RelayTestData.WriteDirectory(
            file.Path,
            _now.AddHours(-2),
            _now.AddMinutes(-1),
            [new NetplayRelayEntry("https://relay.example/")],
            key);

        var loaded = NetplayRelayDirectory.TryLoad(
            file.Path, key.ExportSubjectPublicKeyInfoPem(), false, _now, out var relays, out var error);

        loaded.Should().BeFalse();
        error.Should().Contain("expired");
        relays.Should().BeEmpty();
    }

    [Fact]
    public void SignatureFromAnotherKey_IsRefused()
    {
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var trusted = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var file = new RelayTestFile();
        RelayTestData.WriteDirectory(
            file.Path,
            _now.AddHours(-1),
            _now.AddHours(1),
            [new NetplayRelayEntry("https://relay.example/")],
            signer);

        var loaded = NetplayRelayDirectory.TryLoad(
            file.Path, trusted.ExportSubjectPublicKeyInfoPem(), false, _now, out _, out var error);

        loaded.Should().BeFalse();
        error.Should().Contain("does not verify");
    }

    [Fact]
    public void UnsignedDirectory_NeedsTheDevelopmentOptIn()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var file = new RelayTestFile();
        var entry = new NetplayRelayEntry("https://relay.example/");
        RelayTestData.WriteDirectory(
            file.Path, _now.AddHours(-1), _now.AddHours(1), [entry], signingKey: null);

        var refused = NetplayRelayDirectory.TryLoad(
            file.Path, key.ExportSubjectPublicKeyInfoPem(), false, _now, out _, out var error);
        var accepted = NetplayRelayDirectory.TryLoad(
            file.Path, key.ExportSubjectPublicKeyInfoPem(), true, _now, out var relays, out _);

        refused.Should().BeFalse();
        error.Should().Contain("not signed");
        accepted.Should().BeTrue();
        relays.Should().Equal(entry);
    }

    [Fact]
    public void DirectoryWithMoreThanSixteenRelays_IsRefused()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var file = new RelayTestFile();
        var entries = Enumerable.Range(0, NetplayRelayDirectory.MaxRelays + 1)
            .Select(index => new NetplayRelayEntry($"https://relay{index}.example/"))
            .ToArray();
        RelayTestData.WriteDirectory(
            file.Path, _now.AddHours(-1), _now.AddHours(1), entries, key);

        var loaded = NetplayRelayDirectory.TryLoad(
            file.Path, key.ExportSubjectPublicKeyInfoPem(), false, _now, out _, out var error);

        loaded.Should().BeFalse();
        error.Should().Contain("at most");
    }

    [Fact]
    public void InvalidRelayUrl_IsRefused()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var file = new RelayTestFile();
        RelayTestData.WriteDirectory(
            file.Path,
            _now.AddHours(-1),
            _now.AddHours(1),
            [new NetplayRelayEntry("ftp://relay.example/")],
            key);

        var loaded = NetplayRelayDirectory.TryLoad(
            file.Path, key.ExportSubjectPublicKeyInfoPem(), false, _now, out _, out var error);

        loaded.Should().BeFalse();
        error.Should().Contain("absolute http or https");
    }

    [Theory]
    [InlineData("https://relay.example/a b")]
    [InlineData("https://relay.example/\n")]
    [InlineData(" https://relay.example/")]
    [InlineData("https://relay.example/\u0001")]
    public void RelayUrlWithWhitespaceOrControlCharacters_IsRefused(string url)
    {
        NetplayRelays.TryValidateUrl(url, out var error).Should().BeFalse();
        error.Should().Contain("whitespace");
    }

    [Theory]
    [InlineData("https://Relay.Example:443", "https://relay.example/")]
    [InlineData("http://Relay.Example:80/", "http://relay.example/")]
    [InlineData("https://relay.example:8443/Path?Q=1", "https://relay.example:8443/Path?Q=1")]
    public void CanonicalUrl_NormalizesCaseDefaultPortAndEmptyPath(
        string url,
        string expected)
    {
        NetplayRelays.TryGetCanonicalUrl(url, out var canonical).Should().BeTrue();
        canonical.Should().Be(expected);
    }

    [Fact]
    public void MissingDirectoryFile_IsRefused()
    {
        using var file = new RelayTestFile();

        var loaded = NetplayRelayDirectory.TryLoad(
            file.Path, null, false, _now, out _, out var error);

        loaded.Should().BeFalse();
        error.Should().Contain("does not exist");
    }

    [Fact]
    public void SignedDirectoryWithoutATrustedKey_IsRefused()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var file = new RelayTestFile();
        RelayTestData.WriteDirectory(
            file.Path,
            _now.AddHours(-1),
            _now.AddHours(1),
            [new NetplayRelayEntry("https://relay.example/")],
            key);

        var loaded = NetplayRelayDirectory.TryLoad(
            file.Path, keyText: null, false, _now, out _, out var error);

        loaded.Should().BeFalse();
        error.Should().Contain("no trusted key");
    }

    [Fact]
    public void CanonicalBytes_BindRelayOrder()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var file = new RelayTestFile();
        var first = new NetplayRelayEntry("https://first.example/");
        var second = new NetplayRelayEntry("https://second.example/");
        RelayTestData.WriteDirectory(
            file.Path,
            _now.AddHours(-1),
            _now.AddHours(1),
            [second, first],
            key,
            signedRelays: [first, second]);

        var loaded = NetplayRelayDirectory.TryLoad(
            file.Path, key.ExportSubjectPublicKeyInfoPem(), false, _now, out _, out var error);

        loaded.Should().BeFalse();
        error.Should().Contain("does not verify");
    }

    [Fact]
    public void CanonicalBytes_BindRegionAndContact()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var file = new RelayTestFile();
        var signed = new NetplayRelayEntry("https://relay.example/", "eu-west", "ops@example");
        var tampered = new NetplayRelayEntry("https://relay.example/", "us-east", "evil@example");
        RelayTestData.WriteDirectory(
            file.Path, _now.AddHours(-1), _now.AddHours(1), [tampered], key, signedRelays: [signed]);

        var loaded = NetplayRelayDirectory.TryLoad(
            file.Path, key.ExportSubjectPublicKeyInfoPem(), false, _now, out _, out var error);

        loaded.Should().BeFalse();
        error.Should().Contain("does not verify");
    }

    [Fact]
    public void CanonicalBytes_BindTimestamps()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var file = new RelayTestFile();
        var entry = new NetplayRelayEntry("https://relay.example/");
        var issuedAt = _now.AddHours(-1);
        var signedExpiresAt = _now.AddHours(1);
        var writtenExpiresAt = _now.AddHours(2);
        var canonical = NetplayRelayDirectory.CanonicalBytes(
            issuedAt, signedExpiresAt, [entry]);
        var signature = RelayTestData.Base64Url(key.SignData(
            canonical,
            HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
        RelayTestData.WriteDirectory(
            file.Path, issuedAt, writtenExpiresAt, [entry], signature: signature);

        var loaded = NetplayRelayDirectory.TryLoad(
            file.Path, key.ExportSubjectPublicKeyInfoPem(), false, _now, out _, out var error);

        loaded.Should().BeFalse();
        error.Should().Contain("does not verify");
    }

    [Fact]
    public void StandardBase64Signature_IsAccepted()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var file = new RelayTestFile();
        var entry = new NetplayRelayEntry("https://relay.example/");
        var issuedAt = _now.AddHours(-1);
        var expiresAt = _now.AddHours(1);
        var canonical = NetplayRelayDirectory.CanonicalBytes(issuedAt, expiresAt, [entry]);
        var signature = Convert.ToBase64String(key.SignData(
            canonical,
            HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
        RelayTestData.WriteDirectory(
            file.Path, issuedAt, expiresAt, [entry], signature: signature);

        var loaded = NetplayRelayDirectory.TryLoad(
            file.Path, key.ExportSubjectPublicKeyInfoPem(), false, _now, out var relays, out var error);

        loaded.Should().BeTrue(error);
        relays.Should().Equal(entry);
    }

    [Fact]
    public void MalformedJson_IsRefused()
    {
        using var file = new RelayTestFile();
        File.WriteAllText(file.Path, "{ this is not json");

        var loaded = NetplayRelayDirectory.TryLoad(
            file.Path, null, true, _now, out _, out var error);

        loaded.Should().BeFalse();
        error.Should().Contain("not valid JSON");
    }
}

public sealed class NetplayRelaySelectorTests
{
    [Fact]
    public async Task ReachableRelayIsListedBeforeAnUnreachableDuplicateRun()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var reachable = $"http://127.0.0.1:{port}/";
            var unreachable = $"http://127.0.0.1:{ClosedPort()}/";

            var ordered = await NetplayRelaySelector.OrderAsync(
                [unreachable, reachable, reachable, unreachable], CancellationToken.None);

            ordered.Should().Equal(reachable, unreachable);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task ReachableRelaysAreOrderedByLatencyThenUnreachableOnesAppended()
    {
        var ordered = await NetplayRelaySelector.OrderAsync(
            ["https://slow.example/", "https://fast.example/", "https://down.example/"],
            (host, _, _) => Task.FromResult(host switch
            {
                "fast.example" => (TimeSpan?)TimeSpan.FromMilliseconds(5),
                "slow.example" => TimeSpan.FromMilliseconds(80),
                _ => null,
            }),
            CancellationToken.None);

        ordered.Should().Equal(
            "https://fast.example/", "https://slow.example/", "https://down.example/");
    }

    [Fact]
    public async Task ProbeUsesSchemeDefaultsAndAnExplicitPort()
    {
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);

        await NetplayRelaySelector.OrderAsync(
            [
                "https://secure.example/",
                "http://plain.example/",
                "https://explicit.example:8443/",
            ],
            (host, port, _) =>
            {
                seen[host] = port;
                return Task.FromResult<TimeSpan?>(TimeSpan.Zero);
            },
            CancellationToken.None);

        seen["secure.example"].Should().Be(443);
        seen["plain.example"].Should().Be(80);
        seen["explicit.example"].Should().Be(8443);
    }

    [Fact]
    public async Task InvalidAndDuplicateUrlsAreDropped()
    {
        var ordered = await NetplayRelaySelector.OrderAsync(
            [
                "ftp://bad.example/",
                "https://ok.example/",
                "https://ok.example/",
                "  https://ok.example/  ",
                "not a url",
            ],
            (_, _, _) => Task.FromResult<TimeSpan?>(TimeSpan.FromMilliseconds(1)),
            CancellationToken.None);

        ordered.Should().Equal("https://ok.example/");
    }

    private static int ClosedPort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }
}

public sealed class NetplayRelayResolverTests
{
    [Fact]
    public async Task ExplicitRelayWinsOverEnvironmentDirectoryAndHints()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var file = new RelayTestFile();
        WriteSigned(file, key, $"http://127.0.0.1:{ClosedPort()}/");

        var result = await Resolve(
            explicitText: "https://explicit.example/",
            environmentText: "https://env.example/",
            directoryPath: file.Path,
            key: key.ExportSubjectPublicKeyInfoPem(),
            hints: ["https://hint.example/"]);

        result.ErrorCode.Should().BeNull();
        result.Relays.Should().Equal("https://explicit.example/");
    }

    [Fact]
    public async Task EnvironmentRelayWinsOverTheDirectory()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var file = new RelayTestFile();
        WriteSigned(file, key, $"http://127.0.0.1:{ClosedPort()}/");

        var result = await Resolve(
            environmentText: "https://env.example/",
            directoryPath: file.Path,
            key: key.ExportSubjectPublicKeyInfoPem(),
            hints: ["https://hint.example/"]);

        result.ErrorCode.Should().BeNull();
        result.Relays.Should().Equal("https://env.example/");
    }

    [Fact]
    public async Task DirectoryWinsOverInviteHints()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var file = new RelayTestFile();
        var relay = $"http://127.0.0.1:{ClosedPort()}/";
        WriteSigned(file, key, relay);

        var result = await Resolve(
            directoryPath: file.Path,
            key: key.ExportSubjectPublicKeyInfoPem(),
            hints: ["https://hint.example/"]);

        result.ErrorCode.Should().BeNull();
        result.Relays.Should().Equal(relay);
    }

    [Fact]
    public async Task HintsAreUsedWhenNoSourceIsConfigured()
    {
        var result = await Resolve(hints: ["https://hint.example/"]);

        result.ErrorCode.Should().BeNull();
        result.Relays.Should().Equal("https://hint.example/");
    }

    [Fact]
    public async Task InvalidConfiguredDirectoryFailsClosedInsteadOfUsingHints()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var file = new RelayTestFile();
        var now = DateTimeOffset.UtcNow;
        RelayTestData.WriteDirectory(
            file.Path,
            now.AddHours(-2),
            now.AddMinutes(-1),
            [new NetplayRelayEntry("https://relay.example/")],
            key);

        var result = await Resolve(
            directoryPath: file.Path,
            key: key.ExportSubjectPublicKeyInfoPem(),
            hints: ["https://hint.example/"]);

        result.ErrorCode.Should().Be(NetplayRelayResolver.DirectoryCode);
        result.Relays.Should().BeEmpty();
        result.Error.Should().Contain("expired");
    }

    [Fact]
    public async Task MissingDirectoryFileFailsClosed()
    {
        using var file = new RelayTestFile();

        var result = await Resolve(
            directoryPath: file.Path,
            hints: ["https://hint.example/"]);

        result.ErrorCode.Should().Be(NetplayRelayResolver.DirectoryCode);
        result.Relays.Should().BeEmpty();
    }

    [Fact]
    public async Task UnsignedDirectoryNeedsTheOptIn()
    {
        using var file = new RelayTestFile();
        var relay = $"http://127.0.0.1:{ClosedPort()}/";
        var now = DateTimeOffset.UtcNow;
        RelayTestData.WriteDirectory(
            file.Path,
            now.AddHours(-1),
            now.AddHours(1),
            [new NetplayRelayEntry(relay)]);

        var refused = await Resolve(directoryPath: file.Path);
        var accepted = await Resolve(directoryPath: file.Path, allowUnsigned: true);

        refused.ErrorCode.Should().Be(NetplayRelayResolver.DirectoryCode);
        refused.Relays.Should().BeEmpty();
        accepted.ErrorCode.Should().BeNull();
        accepted.Relays.Should().Equal(relay);
    }

    [Fact]
    public async Task InvalidExplicitRelayFailsBeforeTheDirectoryIsRead()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var file = new RelayTestFile();
        WriteSigned(file, key, $"http://127.0.0.1:{ClosedPort()}/");

        var result = await Resolve(
            explicitText: "ftp://bad.example/",
            directoryPath: file.Path,
            key: key.ExportSubjectPublicKeyInfoPem());

        result.ErrorCode.Should().Be(NetplayRelayResolver.InvalidRelayCode);
        result.Relays.Should().BeEmpty();
    }

    private static Task<NetplayRelayResolution> Resolve(
        string? explicitText = null,
        string? environmentText = null,
        string? directoryPath = null,
        string? key = null,
        bool allowUnsigned = false,
        IReadOnlyList<string>? hints = null) =>
        NetplayRelayResolver.ResolveAsync(
            explicitText,
            environmentText,
            directoryPath,
            key,
            allowUnsigned,
            hints,
            DateTimeOffset.UtcNow,
            CancellationToken.None);

    private static void WriteSigned(RelayTestFile file, ECDsa key, params string[] relays)
    {
        var now = DateTimeOffset.UtcNow;
        RelayTestData.WriteDirectory(
            file.Path,
            now.AddHours(-1),
            now.AddHours(1),
            relays.Select(relay => new NetplayRelayEntry(relay)).ToArray(),
            key);
    }

    private static int ClosedPort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }
}

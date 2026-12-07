using FluentAssertions;
using Re.Module.Netplay;

namespace Re.Module.Netplay.Tests;

/// <summary>The invite is the only thing a host and guest exchange; it must round-trip every
/// routing fact, reject expired or malformed codes without throwing, and stay small enough to
/// paste into a chat.</summary>
public sealed class PartyCodecTests
{
    private static PartyInvite Invite(DateTimeOffset? expires = null) => new(
        Version: 1,
        SessionId: "0123456789abcdef",
        GameId: "example-game",
        Port: 25565,
        EndpointTicket: "endpoint" + new string('a', 128),
        Token: "token-token-token-token-token",
        ExpiresAt: expires ?? DateTimeOffset.UtcNow.AddHours(2),
        Transport: "iroh");

    [Fact]
    public void EncodeDecode_RoundTripsEveryRoutingFact()
    {
        var expected = Invite();

        var code = PartyCodec.Encode(expected);

        code.Should().StartWith(PartyCodec.Prefix);
        code.Length.Should().BeLessThan(4096);
        PartyCodec.TryDecode(code, DateTimeOffset.UtcNow, out var actual, out var error)
            .Should().BeTrue(error);
        actual.Should().Be(expected);
    }

    [Fact]
    public void Decode_Expired_IsRejected()
    {
        var code = PartyCodec.Encode(Invite(DateTimeOffset.UtcNow.AddSeconds(-1)));

        PartyCodec.TryDecode(code, DateTimeOffset.UtcNow, out _, out var error)
            .Should().BeFalse();
        error.Should().Contain("expired");
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-party")]
    [InlineData("RLPARTY1:")]
    [InlineData("RLPARTY1:not-base64")]
    public void Decode_Malformed_IsRejectedWithoutThrowing(string code)
    {
        PartyCodec.TryDecode(code, DateTimeOffset.UtcNow, out _, out var error)
            .Should().BeFalse();
        error.Should().NotBeEmpty();
    }

    [Fact]
    public void Decode_TamperedPayload_IsRejectedWithoutThrowing()
    {
        var code = PartyCodec.Encode(Invite());
        var tampered = code[..^2] + (code[^2] == 'A' ? "BB" : "AA");

        PartyCodec.TryDecode(tampered, DateTimeOffset.UtcNow, out _, out var error)
            .Should().BeFalse();
        error.Should().NotBeEmpty();
    }

    [Fact]
    public void EncodeDecode_RoundTripsRelayHints()
    {
        var expected = Invite() with
        {
            Relays = ["https://relay.example.net/", "http://relay.internal:8080/"],
        };

        var code = PartyCodec.Encode(expected);

        PartyCodec.TryDecode(code, DateTimeOffset.UtcNow, out var actual, out var error)
            .Should().BeTrue(error);
        actual.Should().BeEquivalentTo(expected);
        actual.Relays.Should().Equal(expected.Relays);
    }

    [Theory]
    [InlineData("not-a-url")]
    [InlineData("/relative/path")]
    [InlineData("ftp://relay.example.net/")]
    [InlineData("https://user:pass@relay.example.net/")]
    [InlineData("https:///no-host")]
    public void Decode_InvalidRelayHint_IsRejected(string relay)
    {
        var code = PartyCodec.Encode(Invite() with { Relays = [relay] });

        PartyCodec.TryDecode(code, DateTimeOffset.UtcNow, out _, out var error)
            .Should().BeFalse();
        error.Should().NotBeEmpty();
    }

    [Fact]
    public void Decode_TooManyRelayHints_IsRejected()
    {
        var code = PartyCodec.Encode(Invite() with
        {
            Relays =
            [
                "https://a.example/",
                "https://b.example/",
                "https://c.example/",
                "https://d.example/",
                "https://e.example/",
            ],
        });

        PartyCodec.TryDecode(code, DateTimeOffset.UtcNow, out _, out var error)
            .Should().BeFalse();
        error.Should().Contain("relay hints");
    }

    [Fact]
    public void NewToken_IsUrlSafeAndUnique()
    {
        var first = PartyCodec.NewToken();
        var second = PartyCodec.NewToken();

        first.Should().NotBe(second);
        first.Should().MatchRegex("^[A-Za-z0-9_-]{43}$");
    }
}

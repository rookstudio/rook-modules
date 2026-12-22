using System.Net;
using System.Text.Json;
using FluentAssertions;
using Re.Accounts;
using Re.Accounts.Hytale;

namespace Re.Module.Accounts.Tests;

public sealed class HytaleAccountSessionProviderTests
{
    private const string SessionUrl = "https://sessions.hytale.com/game-session/new";
    private const string VersionUrl = "https://launcher.hytale.com/version/release/launcher.json";

    [Fact]
    public async Task DerivesTheIdentityAndSessionValuesWithLauncherHeaders()
    {
        var handler = new HytaleApiHandler()
            .Route(VersionUrl, $$"""{"version":"{{AccountTestData.Version}}"}""")
            .Route(
                SessionUrl,
                "POST",
                """
                {
                  "identityToken": "identity-token-value",
                  "sessionToken": "session-token-value",
                  "expiresAt": "2026-01-01T00:00:00Z"
                }
                """);
        var provider = new HytaleAccountProvider(handler.CreateClient());

        var result = await provider.CreateSessionAsync(
            AccountTestData.Hytale(),
            "access-token",
            new AccountSessionRequest(HytaleAccountProvider.GameSessionCapability));

        result.Values.Select(value => (value.Name, value.Value)).Should().Equal(
            ("identity-token", "identity-token-value"),
            ("session-token", "session-token-value"));
        result.Values.Should().OnlyContain(value => value.Secret);
        result.ExpiryUtc.Should().Be(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));

        var request = handler.Single("POST", SessionUrl);
        request.Header("Authorization").Should().Be("Bearer access-token");
        request.Header("User-Agent").Should().Be("hytale-launcher/2026.01.02");
        request.Header("x-hytale-launcher-version").Should().Be("2026.01.02");
        request.Header("x-hytale-launcher-branch").Should().Be("release");
        using var body = JsonDocument.Parse(request.Body!);
        body.RootElement.GetProperty("uuid").GetString().Should().Be(AccountTestData.Uuid);
    }

    [Fact]
    public async Task RefusesAnotherCapabilityBeforeAnyRequest()
    {
        var handler = new HytaleApiHandler();
        var provider = new HytaleAccountProvider(handler.CreateClient());

        var create = () => provider.CreateSessionAsync(
            AccountTestData.Hytale(),
            "access-token",
            new AccountSessionRequest("other:session"));

        var exception = await create.Should().ThrowAsync<AccountProviderException>();
        exception.Which.Code.Should().Be("capability-unavailable");
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task RefusesAnIncompleteSessionWithoutReturningPartialValues()
    {
        var handler = new HytaleApiHandler()
            .Route(VersionUrl, $$"""{"version":"{{AccountTestData.Version}}"}""")
            .Route(SessionUrl, "POST", """{"identityToken":"only-one"}""");
        var provider = new HytaleAccountProvider(handler.CreateClient());

        var create = () => provider.CreateSessionAsync(
            AccountTestData.Hytale(),
            "access-token",
            new AccountSessionRequest(HytaleAccountProvider.GameSessionCapability));

        var exception = await create.Should().ThrowAsync<AccountProviderException>();
        exception.Which.Code.Should().Be("session-incomplete");
    }

    [Fact]
    public async Task ReportsAProviderRefusalWithoutEchoingTheBody()
    {
        var handler = new HytaleApiHandler()
            .Route(VersionUrl, $$"""{"version":"{{AccountTestData.Version}}"}""")
            .Route(
                SessionUrl,
                "POST",
                """{"error":"secret-proxy-body"}""",
                HttpStatusCode.Unauthorized);
        var provider = new HytaleAccountProvider(handler.CreateClient());

        var create = () => provider.CreateSessionAsync(
            AccountTestData.Hytale(),
            "access-token",
            new AccountSessionRequest(HytaleAccountProvider.GameSessionCapability));

        var exception = await create.Should().ThrowAsync<AccountProviderException>();
        exception.Which.Code.Should().Be("session-refused");
        exception.Which.Message.Should().NotContain("secret-proxy-body");
    }
}

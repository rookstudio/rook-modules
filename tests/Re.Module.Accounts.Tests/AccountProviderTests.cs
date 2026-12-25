using System.Net;
using System.Text;
using FluentAssertions;
using Re.Accounts;
using Re.Accounts.ElyBy;
using Re.Accounts.Microsoft;
using Re.Module.Testing;

namespace Re.Module.Accounts.Tests;

public sealed class AccountProviderTests
{
    [Fact]
    public async Task ElyByRefreshKeepsHttpStatusAndOAuthErrorDetail()
    {
        var handler = new TestHttpHandler();
        handler.Map(
            request => request.Method == HttpMethod.Post
                && request.RequestUri == new Uri("https://account.ely.by/api/oauth2/v1/token"),
            _ => Json(
                HttpStatusCode.Unauthorized,
                """{"error":"invalid_grant","error_description":"refresh token expired"}"""));
        var provider = new ElyByAccountProvider(handler.CreateClient(), "client");

        var exception = await FluentActions.Awaiting(() => provider.RefreshAsync(
                Account(),
                new AccountCredential { AccessToken = "old", RefreshToken = "refresh" }))
            .Should().ThrowAsync<AccountProviderException>();

        exception.Which.Code.Should().Be("refresh-rejected");
        exception.Which.Message.Should().Contain("401")
            .And.Contain("invalid_grant")
            .And.Contain("refresh token expired");
    }

    [Fact]
    public async Task ElyByRefreshRejectsAProfileWithoutAUuid()
    {
        var handler = new TestHttpHandler();
        handler.Map(
            request => request.Method == HttpMethod.Post
                && request.RequestUri == new Uri("https://account.ely.by/api/oauth2/v1/token"),
            _ => Json(
                HttpStatusCode.OK,
                """{"access_token":"access","refresh_token":"refresh","expires_in":3600}"""));
        handler.Map(
            request => request.Method == HttpMethod.Get
                && request.RequestUri == new Uri("https://account.ely.by/api/account/v1/info"),
            _ => Json(
                HttpStatusCode.OK,
                """{"id":42,"username":"Steve","uuid":null}"""));
        var provider = new ElyByAccountProvider(handler.CreateClient(), "client");

        var exception = await FluentActions.Awaiting(() => provider.RefreshAsync(
                Account(),
                new AccountCredential { AccessToken = "old", RefreshToken = "refresh" }))
            .Should().ThrowAsync<AccountProviderException>();

        exception.Which.Code.Should().Be("refresh-incomplete");
        exception.Which.Message.Should().Contain("UUID");
    }

    [Fact]
    public async Task MicrosoftRefreshReportsRateLimitAndOAuthDescription()
    {
        var handler = new TestHttpHandler();
        handler.Map(
            request => request.Method == HttpMethod.Post
                && request.RequestUri == new Uri(
                    "https://login.microsoftonline.com/consumers/oauth2/v2.0/token"),
            _ => Json(
                HttpStatusCode.TooManyRequests,
                """{"error":"temporarily_unavailable","error_description":"try later"}"""));
        var provider = new MicrosoftAccountProvider(handler.CreateClient(), "client");

        var exception = await FluentActions.Awaiting(() => provider.RefreshAsync(
                Account(provider: MicrosoftAccountProvider.ProviderId),
                new AccountCredential { AccessToken = "old", RefreshToken = "refresh" }))
            .Should().ThrowAsync<AccountProviderException>();

        exception.Which.Code.Should().Be("rate-limited");
        exception.Which.Message.Should().Contain("429")
            .And.Contain("temporarily_unavailable")
            .And.Contain("try later");
    }

    [Fact]
    public async Task RefreshRefusesAProviderProfileThatChangedIdentity()
    {
        var accounts = new TestAccounts();
        var provider = new FakeAccountProvider
        {
            OnRefresh = (_, _, _) => Task.FromResult(
                new AccountLoginResult(
                    new AccountDraft("fake:one", "Fake User", "different-profile"),
                    new AccountCredential { AccessToken = "new", RefreshToken = "new-refresh" })),
        };
        accounts.Providers.Register(provider);
        var handle = await accounts.Vault.StoreAsync(
            AccountCredentialCodec.Serialize(new AccountCredential
            {
                AccessToken = "old",
                RefreshToken = "old-refresh",
            }));
        var account = new Account
        {
            Id = "fake:one",
            Provider = "fake",
            Username = "Fake User",
            ProfileId = "original-profile",
            CredentialHandle = handle.Value,
        };
        await accounts.Repository.SaveAsync(account);

        var exception = await FluentActions.Awaiting(
                () => accounts.Service.RefreshAsync(account))
            .Should().ThrowAsync<AccountProviderException>();

        exception.Which.Code.Should().Be("identity-mismatch");
        var stored = await accounts.Repository.GetAsync(account.Id);
        stored.Should().NotBeNull();
        stored!.ProfileId.Should().Be("original-profile");
        stored.CredentialHandle.Should().Be(handle.Value);
    }

    [Fact]
    public async Task MicrosoftAdvertisesAndDerivesBothSessionCapabilities()
    {
        const string canonicalUuid = "00112233-4455-6677-8899-aabbccddeeff";
        var provider = new MicrosoftAccountProvider(new TestHttpHandler().CreateClient(), "client");
        var account = Account(provider: MicrosoftAccountProvider.ProviderId) with
        {
            Username = "Steve",
            ProfileId = "{00112233-4455-6677-8899-AABBCCDDEEFF}",
            Profiles = new Dictionary<string, string>
            {
                ["minecraft:java"] = "{00112233-4455-6677-8899-AABBCCDDEEFF}",
            },
        };

        provider.Capabilities.Should().BeEquivalentTo(
            MicrosoftAccountProvider.JavaSessionCapability,
            "minecraft:client-download",
            MicrosoftAccountProvider.GameSessionCapability);

        var game = await provider.CreateSessionAsync(
            account,
            "access-token",
            new AccountSessionRequest(MicrosoftAccountProvider.GameSessionCapability));
        var java = await provider.CreateSessionAsync(
            account,
            "access-token",
            new AccountSessionRequest(MicrosoftAccountProvider.JavaSessionCapability));

        foreach (var result in new[] { game, java })
        {
            result.ExpiryUtc.Should().BeNull();
            result.Values.Should().BeEquivalentTo(
            [
                new AccountSessionValue("username", "Steve", Secret: false),
                new AccountSessionValue("uuid", canonicalUuid, Secret: false),
                new AccountSessionValue("user-type", "msa", Secret: false),
                new AccountSessionValue("access-token", "access-token"),
            ]);
        }

        var unknown = await FluentActions.Awaiting(() => provider.CreateSessionAsync(
                account,
                "access-token",
                new AccountSessionRequest("minecraft:unknown-session")))
            .Should().ThrowAsync<AccountProviderException>();
        unknown.Which.Code.Should().Be("capability-unavailable");

        var missingToken = await FluentActions.Awaiting(() => provider.CreateSessionAsync(
                account,
                " ",
                new AccountSessionRequest(MicrosoftAccountProvider.GameSessionCapability)))
            .Should().ThrowAsync<AccountProviderException>();
        missingToken.Which.Code.Should().Be("credential-missing");
    }

    [Fact]
    public async Task MicrosoftSessionFallsBackToThePrimaryProfileAndRejectsInvalidUuids()
    {
        const string canonicalUuid = "00112233-4455-6677-8899-aabbccddeeff";
        var provider = new MicrosoftAccountProvider(new TestHttpHandler().CreateClient(), "client");
        var account = Account(provider: MicrosoftAccountProvider.ProviderId) with
        {
            Username = "Steve",
            ProfileId = "{00112233-4455-6677-8899-AABBCCDDEEFF}",
            Profiles = null,
        };

        var result = await provider.CreateSessionAsync(
            account,
            "access-token",
            new AccountSessionRequest(MicrosoftAccountProvider.GameSessionCapability));
        result.Values.Should().Contain(new AccountSessionValue("uuid", canonicalUuid, Secret: false));
        result.Values.Should().Contain(new AccountSessionValue("access-token", "access-token"));

        var invalid = await FluentActions.Awaiting(() => provider.CreateSessionAsync(
                account with { ProfileId = "not-a-uuid" },
                "access-token",
                new AccountSessionRequest(MicrosoftAccountProvider.GameSessionCapability)))
            .Should().ThrowAsync<AccountProviderException>();
        invalid.Which.Code.Should().Be("session-incomplete");
    }

    [Fact]
    public async Task ElyByAdvertisesAndDerivesOnlyTheGenericGameSession()
    {
        const string canonicalUuid = "00112233-4455-6677-8899-aabbccddeeff";
        var provider = new ElyByAccountProvider(new TestHttpHandler().CreateClient(), "client");
        var account = Account() with
        {
            Username = "Alex",
            ProfileId = null,
            Profiles = new Dictionary<string, string>
            {
                ["minecraft:java"] = "{00112233-4455-6677-8899-AABBCCDDEEFF}",
            },
        };

        provider.Capabilities.Should().Contain([ElyByAccountProvider.GameSessionCapability, "minecraft:client-download"]);
        provider.Capabilities.Should().NotContain("minecraft:java-session");

        var result = await provider.CreateSessionAsync(
            account,
            "access-token",
            new AccountSessionRequest(ElyByAccountProvider.GameSessionCapability));
        result.ExpiryUtc.Should().BeNull();
        result.Values.Should().BeEquivalentTo(
        [
            new AccountSessionValue("username", "Alex", Secret: false),
            new AccountSessionValue("uuid", canonicalUuid, Secret: false),
            new AccountSessionValue("user-type", "elyby", Secret: false),
            new AccountSessionValue("access-token", "access-token"),
        ]);

        var java = await FluentActions.Awaiting(() => provider.CreateSessionAsync(
                account,
                "access-token",
                new AccountSessionRequest("other:session")))
            .Should().ThrowAsync<AccountProviderException>();
        java.Which.Code.Should().Be("capability-unavailable");

        var missingUuid = await FluentActions.Awaiting(() => provider.CreateSessionAsync(
                account with { Profiles = null, ProfileId = null },
                "access-token",
                new AccountSessionRequest(ElyByAccountProvider.GameSessionCapability)))
            .Should().ThrowAsync<AccountProviderException>();
        missingUuid.Which.Code.Should().Be("session-incomplete");
    }

    private static Account Account(string provider = ElyByAccountProvider.ProviderId) => new()
    {
        Id = $"{provider}:one",
        Provider = provider,
        Username = "Old Name",
        ProfileId = Guid.NewGuid().ToString(),
        CredentialHandle = "handle",
    };

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
}

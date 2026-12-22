using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Re.Accounts;
using Re.Accounts.SS14;

namespace Re.Module.Accounts.Tests;

public sealed class SS14AccountProviderTests
{
    [Fact]
    public async Task AuthenticatesAndNormalizesTheSession()
    {
        var user = Guid.NewGuid();
        var handler = new FakeHandler(_ => Task.FromResult(FakeHandler.Json(new
        {
            token = "secret-token",
            username = "Player",
            userId = user,
            expireTime = DateTimeOffset.UtcNow.AddDays(30),
        })));
        var auth = new SS14AuthClient(new HttpClient(handler));

        var session = await auth.AuthenticateAsync("Player", "hunter2", null);

        session.Token.Should().Be("secret-token");
        session.Username.Should().Be("Player");
        session.UserId.Should().Be(user.ToString());
        handler.Requests.Should().ContainSingle();
        handler.Requests[0].RequestUri!.AbsolutePath.Should().Be("/api/auth/authenticate");
    }

    [Fact]
    public async Task MapsDeniedCredentialsToAStableCode()
    {
        var handler = new FakeHandler(_ => Task.FromResult(FakeHandler.Json(new
        {
            errors = new[] { "bad password" },
            code = "InvalidCredentials",
        }, HttpStatusCode.Unauthorized)));
        var auth = new SS14AuthClient(new HttpClient(handler));

        var action = () => auth.AuthenticateAsync("Player", "wrong", null);

        await action.Should().ThrowAsync<AccountProviderException>()
            .Where(exception => exception.Code == "ss14.auth-invalid-credentials");
    }

    [Fact]
    public async Task MapsTwoFactorAndLockedAccounts()
    {
        var tfa = new SS14AuthClient(new HttpClient(new FakeHandler(_ =>
            Task.FromResult(FakeHandler.Json(new
            {
                errors = Array.Empty<string>(),
                code = "TfaRequired",
            }, HttpStatusCode.Unauthorized)))));
        await FluentActions.Awaiting(() => tfa.AuthenticateAsync("P", "p", null))
            .Should().ThrowAsync<AccountProviderException>()
            .Where(exception => exception.Code == "ss14.auth-tfa-required");
        var locked = new SS14AuthClient(new HttpClient(new FakeHandler(_ =>
            Task.FromResult(FakeHandler.Json(new
            {
                errors = Array.Empty<string>(),
                code = "AccountLocked",
            }, HttpStatusCode.Unauthorized)))));
        await FluentActions.Awaiting(() => locked.AuthenticateAsync("P", "p", null))
            .Should().ThrowAsync<AccountProviderException>()
            .Where(exception => exception.Code == "ss14.auth-locked");
    }

    [Fact]
    public async Task ProviderAsksForTfaOnlyAfterTheServerRequiresIt()
    {
        var calls = 0;
        var asked = 0;
        var userId = Guid.NewGuid();
        var handler = new FakeHandler(request =>
        {
            calls++;
            return Task.FromResult(calls == 1
                ? FakeHandler.Json(new
                {
                    errors = Array.Empty<string>(),
                    code = "TfaRequired",
                }, HttpStatusCode.Unauthorized)
                : FakeHandler.Json(new
                {
                    token = "token",
                    username = "Player",
                    userId,
                    expireTime = DateTimeOffset.UtcNow.AddDays(1),
                }));
        });
        var provider = new SS14AccountProvider(new SS14AuthClient(new HttpClient(handler)));

        var result = await provider.LoginAsync(new AccountLoginRequest(
            (_, _, _) => Task.CompletedTask)
        {
            AskCredentials = (_, _) => Task.FromResult<AccountCredentialInput?>(
                new AccountCredentialInput("Player", "hunter2")),
            AskSecret = (label, hint, _) =>
            {
                asked++;
                label.Should().Contain("two-factor");
                hint.Should().NotBeNullOrWhiteSpace();
                return Task.FromResult<string?>("123456");
            },
        });

        asked.Should().Be(1);
        calls.Should().Be(2);
        result.Credential!.AccessToken.Should().Be("token");
        result.Draft.ProviderAccountId.Should().Be(userId.ToString());
        result.Draft.ProfileId.Should().Be(userId.ToString());
        result.Draft.DisplayName.Should().Be("Player");
        result.Draft.Profiles.Should().ContainKeys("ss14:user-id", "ss14:name");
        result.Draft.Profiles!["ss14:user-id"].Should().Be(userId.ToString());
        result.Draft.Profiles!["ss14:name"].Should().Be("Player");
        result.Credential.RefreshToken.Should().BeNull();
    }

    [Fact]
    public async Task ProviderRefusesANonInteractiveLoginBeforeAnyRequest()
    {
        var handler = new FakeHandler(_ => Task.FromException<HttpResponseMessage>(
            new InvalidOperationException("no request expected")));
        var provider = new SS14AccountProvider(new SS14AuthClient(new HttpClient(handler)));

        var action = () => provider.LoginAsync(new AccountLoginRequest(
            (_, _, _) => Task.CompletedTask));

        await action.Should().ThrowAsync<AccountProviderException>()
            .Where(exception => exception.Code == "interactive-login-required");
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task RefreshReportsAnExpiredSessionAndPingReportsFalse()
    {
        var handler = new FakeHandler(_ => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.Unauthorized)));
        var auth = new SS14AuthClient(new HttpClient(handler));
        await FluentActions.Awaiting(() => auth.RefreshAsync("token"))
            .Should().ThrowAsync<AccountProviderException>()
            .Where(exception => exception.Code == "ss14.auth-expired");
        (await auth.PingAsync("token")).Should().BeFalse();
    }

    [Fact]
    public async Task ProviderRefreshesTheCredentialThroughTheAuthEndpoint()
    {
        var expiry = DateTimeOffset.UtcNow.AddDays(1);
        var handler = new FakeHandler(request =>
        {
            request.RequestUri!.AbsolutePath.Should().Be("/api/auth/refresh");
            return Task.FromResult(FakeHandler.Json(new
            {
                newToken = "new-token",
                expireTime = expiry,
            }));
        });
        var provider = new SS14AccountProvider(new SS14AuthClient(new HttpClient(handler)));

        var result = await provider.RefreshAsync(
            new Account
            {
                Id = "ss14:player",
                Provider = SS14AccountProvider.ProviderId,
                Username = "Player",
                ProfileId = "11111111-1111-4111-8111-111111111111",
            },
            new AccountCredential { AccessToken = "old-token" });

        result.Credential!.AccessToken.Should().Be("new-token");
        result.Draft.DisplayName.Should().Be("Player");
        result.Draft.ProviderAccountId.Should().Be("11111111-1111-4111-8111-111111111111");
        result.Draft.ExpiryUtc.Should().Be(expiry);
    }

    [Fact]
    public async Task UsesTheFallbackOnlyWhenThePrimaryFails()
    {
        var primary = 0;
        var fallback = 0;
        var handler = new FakeHandler(request =>
        {
            if (request.RequestUri!.Host == "primary.test")
            {
                primary++;
                throw new HttpRequestException("offline");
            }
            fallback++;
            return Task.FromResult(FakeHandler.Json(new
            {
                token = "token",
                username = "Player",
                userId = Guid.NewGuid(),
                expireTime = DateTimeOffset.UtcNow.AddDays(1),
            }));
        });
        var auth = new SS14AuthClient(new HttpClient(handler), new SS14AuthOptions
        {
            Url = "https://primary.test/",
            FallbackUrl = "https://fallback.test/",
        });

        var session = await auth.AuthenticateAsync("Player", "pass", null);

        session.Token.Should().Be("token");
        primary.Should().BeGreaterThan(0);
        fallback.Should().Be(1);
    }

    [Fact]
    public async Task DerivesTheAccessTokenSessionMaterial()
    {
        var provider = new SS14AccountProvider(new SS14AuthClient(
            new HttpClient(new FakeHandler(_ => Task.FromException<HttpResponseMessage>(
                new InvalidOperationException("no request expected"))))));

        var result = await provider.CreateSessionAsync(
            new Account
            {
                Id = "ss14:player",
                Provider = SS14AccountProvider.ProviderId,
                Username = "Player",
            },
            "access-token",
            new AccountSessionRequest(SS14AuthClient.Capability));

        var value = result.Values.Should().ContainSingle().Subject;
        value.Name.Should().Be(SS14AccountProvider.AccessTokenMaterial);
        value.Value.Should().Be("access-token");
        value.Secret.Should().BeTrue();
        result.ExpiryUtc.Should().BeNull();
    }

    [Fact]
    public async Task RefusesAnUnsupportedCapabilityOrMissingTokenBeforeDerivingMaterial()
    {
        var provider = new SS14AccountProvider(new SS14AuthClient(
            new HttpClient(new FakeHandler(_ => Task.FromException<HttpResponseMessage>(
                new InvalidOperationException("no request expected"))))));
        var account = new Account
        {
            Id = "ss14:player",
            Provider = SS14AccountProvider.ProviderId,
            Username = "Player",
        };

        var capability = () => provider.CreateSessionAsync(
            account, "access-token", new AccountSessionRequest("other:session"));
        var missing = () => provider.CreateSessionAsync(
            account, " ", new AccountSessionRequest(SS14AuthClient.Capability));

        await capability.Should().ThrowAsync<AccountProviderException>()
            .Where(exception => exception.Code == "capability-unavailable");
        await missing.Should().ThrowAsync<AccountProviderException>()
            .Where(exception => exception.Code == "credential-missing");
    }

    private sealed class FakeHandler(
        Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return await handler(request).ConfigureAwait(false);
        }

        public static HttpResponseMessage Json(
            object value, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status)
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(
                        value, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
                    Encoding.UTF8,
                    "application/json"),
            };
    }
}

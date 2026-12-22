using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Re.Accounts;
using Re.Accounts.Hytale;

namespace Re.Module.Accounts.Tests;

public sealed class HytaleAccountProviderTests
{
    private const string TokenUrl = "https://oauth.accounts.hytale.com/oauth2/token";
    private const string VersionUrl = "https://launcher.hytale.com/version/release/launcher.json";
    private const string LauncherDataUrl = "https://account-data.hytale.com/my-account/get-launcher-data";

    [Fact]
    public async Task LoginRunsPkceAndMapsTheFirstProfileWithLauncherHeaders()
    {
        var handler = new HytaleApiHandler()
            .Route(VersionUrl, $$"""{"version":"{{AccountTestData.Version}}"}""")
            .Route(
                TokenUrl,
                "POST",
                """{"access_token":"access-token-1","refresh_token":"refresh-token-1","expires_in":3600}""")
            .Route(
                request => request.RequestUri!.AbsoluteUri.StartsWith(LauncherDataUrl, StringComparison.Ordinal),
                () => HytaleApiHandler.Json(
                    HttpStatusCode.OK,
                    AccountTestData.LauncherData(
                        extra: [(AccountTestData.OtherUuid, "Alex")])));
        var receiver = new FakeAuthorizationReceiver("authorization-code");
        var provider = new HytaleAccountProvider(handler.CreateClient(), receiver);
        AccountChallenge? presented = null;

        var result = await provider.LoginAsync(new AccountLoginRequest(
            (challenge, _) =>
            {
                presented = challenge;
                return Task.CompletedTask;
            }));

        receiver.Started.Should().BeTrue();
        receiver.ExpectedState.Should().NotBeNullOrWhiteSpace();
        presented.Should().NotBeNull();
        presented!.Kind.Should().Be(AccountChallengeKind.BrowserUri);
        presented.Code.Should().BeNull();

        var authorization = new Uri(presented.Uri!);
        authorization.AbsoluteUri.Should().StartWith(
            "https://oauth.accounts.hytale.com/oauth2/auth?");
        Query(authorization, "client_id").Should().Be("hytale-launcher");
        Query(authorization, "redirect_uri").Should().Be(
            "http://127.0.0.1:43210/authorization-callback");
        Query(authorization, "response_type").Should().Be("code");
        Query(authorization, "scope").Should().Be("openid offline auth:launcher");
        Query(authorization, "code_challenge_method").Should().Be("S256");

        var stateJson = JsonDocument.Parse(
            Convert.FromBase64String(Query(authorization, "state"))).RootElement;
        stateJson.GetProperty("port").GetInt32().Should().Be(43210);
        stateJson.GetProperty("state").GetString().Should().NotBeNullOrWhiteSpace();
        receiver.ExpectedState.Should().Be(Query(authorization, "state"));

        var exchange = handler.Single("POST", TokenUrl);
        exchange.ContentType.Should().Be("application/x-www-form-urlencoded");
        var form = exchange.Form();
        form["grant_type"].Should().Be("authorization_code");
        form["code"].Should().Be("authorization-code");
        form["redirect_uri"].Should().Be("http://127.0.0.1:43210/authorization-callback");
        form["client_id"].Should().Be("hytale-launcher");
        form["code_verifier"].Should().NotBeNullOrWhiteSpace();
        form.GetValueOrDefault("code_challenge").Should().BeNull();
        Challenge(form["code_verifier"]).Should().Be(Query(authorization, "code_challenge"));

        var launcherData = handler.Single("GET", LauncherDataUrl);
        launcherData.Uri.Query.Should().Contain("client_id=hytale-launcher");
        launcherData.Header("Authorization").Should().Be("Bearer access-token-1");
        launcherData.Header("User-Agent").Should().Be(
            $"hytale-launcher/{AccountTestData.Version}");
        launcherData.Header("x-hytale-launcher-version").Should().Be(AccountTestData.Version);
        launcherData.Header("x-hytale-launcher-branch").Should().Be("release");

        result.Draft.ProviderAccountId.Should().Be(AccountTestData.Uuid);
        result.Draft.ProfileId.Should().Be(AccountTestData.Uuid);
        result.Draft.DisplayName.Should().Be("Steve");
        result.Draft.Profiles.Should().NotBeNull();
        var profiles = result.Draft.Profiles!;
        profiles["hytale:uuid"].Should().Be(AccountTestData.Uuid);
        profiles["hytale:name"].Should().Be("Steve");
        profiles["hytale:owner"].Should().Be("owner-1");
        profiles[$"hytale:profile:{AccountTestData.Uuid}"].Should().Be("Steve");
        profiles[$"hytale:profile:{AccountTestData.OtherUuid}"].Should().Be("Alex");
        profiles.Should().HaveCount(5);
        result.Draft.ExpiryUtc.Should().BeCloseTo(
            DateTimeOffset.UtcNow.AddHours(1), TimeSpan.FromMinutes(1));
        result.Credential.Should().NotBeNull();
        result.Credential!.AccessToken.Should().Be("access-token-1");
        result.Credential.RefreshToken.Should().Be("refresh-token-1");
    }

    [Fact]
    public async Task RefreshRejectsAProfileWithAChangedUuid()
    {
        var handler = new HytaleApiHandler()
            .Route(VersionUrl, $$"""{"version":"{{AccountTestData.Version}}"}""")
            .Route(
                TokenUrl,
                "POST",
                """{"access_token":"access-token-new","refresh_token":"refresh-token-new","expires_in":3600}""")
            .Route(
                request => request.RequestUri!.AbsoluteUri.StartsWith(LauncherDataUrl, StringComparison.Ordinal),
                () => HytaleApiHandler.Json(
                    HttpStatusCode.OK,
                    AccountTestData.LauncherData(
                        AccountTestData.OtherUuid, "Alex")));
        var provider = new HytaleAccountProvider(handler.CreateClient());

        var exception = await FluentActions.Awaiting(() => provider.RefreshAsync(
                AccountTestData.Hytale(),
                new AccountCredential
                {
                    AccessToken = "old-access",
                    RefreshToken = "refresh-token",
                }))
            .Should().ThrowAsync<AccountProviderException>();

        exception.Which.Code.Should().Be("identity-mismatch");
        exception.Which.Message.Should().NotContain("access-token-new")
            .And.NotContain("refresh-token-new");
        var refresh = handler.Single("POST", TokenUrl).Form();
        refresh["grant_type"].Should().Be("refresh_token");
        refresh["refresh_token"].Should().Be("refresh-token");
        refresh["client_id"].Should().Be("hytale-launcher");
    }

    [Fact]
    public async Task LoginReportsNoProfileAndNeverLeaksTheAccessToken()
    {
        var handler = new HytaleApiHandler()
            .Route(VersionUrl, """{"version":"2026.01.02"}""")
            .Route(
                TokenUrl,
                "POST",
                """{"access_token":"secret-access-token","refresh_token":"secret-refresh-token","expires_in":3600}""")
            .Route(
                request => request.RequestUri!.AbsoluteUri.StartsWith(LauncherDataUrl, StringComparison.Ordinal),
                () => HytaleApiHandler.Json(HttpStatusCode.OK, """{"owner":"owner-1","profiles":[]}"""));
        var provider = new HytaleAccountProvider(
            handler.CreateClient(),
            new FakeAuthorizationReceiver("code"));

        var exception = await FluentActions.Awaiting(() => provider.LoginAsync(
                new AccountLoginRequest((_, _, _) => Task.CompletedTask)))
            .Should().ThrowAsync<AccountProviderException>();

        exception.Which.Code.Should().Be("no-profile");
        exception.Which.Message.Should().NotContain("secret-access-token")
            .And.NotContain("secret-refresh-token");
    }

    [Fact]
    public async Task LoginTimesOutWhenTheCallbackNeverArrives()
    {
        var handler = new HytaleApiHandler();
        var receiver = new FakeAuthorizationReceiver(
            "unused",
            async ct =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return "unreachable";
            });
        var provider = new HytaleAccountProvider(
            handler.CreateClient(),
            receiver,
            authorizationTimeout: TimeSpan.FromMilliseconds(80));

        var exception = await FluentActions.Awaiting(() => provider.LoginAsync(
                new AccountLoginRequest((_, _, _) => Task.CompletedTask)))
            .Should().ThrowAsync<AccountProviderException>();

        exception.Which.Code.Should().Be("timeout");
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task RejectedAuthorizationNeverEchoesResponseTokens()
    {
        var handler = new HytaleApiHandler().Route(
            TokenUrl,
            "POST",
            """{"error":"invalid_grant","access_token":"leaked-access","refresh_token":"leaked-refresh"}""",
            HttpStatusCode.BadRequest);
        var provider = new HytaleAccountProvider(
            handler.CreateClient(),
            new FakeAuthorizationReceiver("code"));

        var exception = await FluentActions.Awaiting(() => provider.LoginAsync(
                new AccountLoginRequest((_, _, _) => Task.CompletedTask)))
            .Should().ThrowAsync<AccountProviderException>();

        exception.Which.Code.Should().Be("authorization-failed");
        exception.Which.Message.Should().NotContain("leaked-access")
            .And.NotContain("leaked-refresh");
    }

    private static string Query(Uri uri, string name)
    {
        foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = pair.IndexOf('=', StringComparison.Ordinal);
            if (separator >= 0
                && string.Equals(pair[..separator], name, StringComparison.Ordinal))
            {
                return Uri.UnescapeDataString(pair[(separator + 1)..]);
            }
        }

        return string.Empty;
    }

    private static string Challenge(string verifier)
    {
        var hash = SHA256.HashData(Encoding.ASCII.GetBytes(verifier));
        return Convert.ToBase64String(hash).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }
}

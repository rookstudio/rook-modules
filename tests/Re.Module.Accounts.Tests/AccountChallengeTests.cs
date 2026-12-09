using FluentAssertions;
using Re.Accounts;

namespace Re.Module.Accounts.Tests;

/// <summary>The account contract must carry every first-party auth shape, not just device code.
/// These fakes exercise each challenge and prompt path through the same provider interface.</summary>
public sealed class AccountChallengeTests
{
    [Fact]
    public async Task EveryShapeLogsInThroughItsOwnPrompt()
    {
        foreach (var kind in Enum.GetValues<AccountChallengeKind>())
        {
            var provider = new ShapeProvider(kind);
            AccountChallenge? shown = null;
            var credentialsAsked = 0;
            var secretsAsked = 0;
            var request = new AccountLoginRequest(
                (challenge, _) =>
                {
                    shown = challenge;
                    return Task.CompletedTask;
                })
            {
                AskCredentials = (prompt, _) =>
                {
                    credentialsAsked++;
                    prompt.RequiresTotp.Should().BeFalse();
                    return Task.FromResult<AccountCredentialInput?>(
                        new AccountCredentialInput("Player", "password"));
                },
                AskSecret = (label, hint, _) =>
                {
                    secretsAsked++;
                    label.Should().NotBeNullOrWhiteSpace();
                    return Task.FromResult<string?>("api-key");
                },
            };

            var result = await provider.LoginAsync(request);

            result.Draft.ProviderAccountId.Should().Be(kind.ToString());
            switch (kind)
            {
                case AccountChallengeKind.DeviceCode:
                    shown!.Kind.Should().Be(AccountChallengeKind.DeviceCode);
                    shown.Code.Should().Be("ABCD-EFGH");
                    shown.Uri.Should().Be("https://example.test/device");
                    credentialsAsked.Should().Be(0);
                    secretsAsked.Should().Be(0);
                    break;
                case AccountChallengeKind.BrowserUri:
                    shown!.Kind.Should().Be(AccountChallengeKind.BrowserUri);
                    shown.Code.Should().BeNull();
                    shown.Uri.Should().Be("https://example.test/authorize");
                    credentialsAsked.Should().Be(0);
                    secretsAsked.Should().Be(0);
                    break;
                case AccountChallengeKind.Credentials:
                    shown!.Kind.Should().Be(AccountChallengeKind.Credentials);
                    credentialsAsked.Should().Be(1);
                    secretsAsked.Should().Be(0);
                    break;
                case AccountChallengeKind.ApiKey:
                    shown!.Kind.Should().Be(AccountChallengeKind.ApiKey);
                    shown.Label.Should().Be("Test API key");
                    credentialsAsked.Should().Be(0);
                    secretsAsked.Should().Be(1);
                    break;
                case AccountChallengeKind.None:
                    shown.Should().BeNull();
                    credentialsAsked.Should().Be(0);
                    secretsAsked.Should().Be(0);
                    break;
                default:
                    throw new ArgumentOutOfRangeException();
            }
        }
    }

    [Fact]
    public async Task LegacyThreeStringCallbackMapsBrowserAndDeviceCodes()
    {
        var calls = new List<(string Code, string Uri)>();
        var request = new AccountLoginRequest((code, uri, _) =>
        {
            calls.Add((code, uri));
            return Task.CompletedTask;
        });

        await request.PresentChallenge(
            AccountChallenge.Browser("https://example.test/browser"), default);
        await request.PresentChallenge(
            AccountChallenge.DeviceCode("CODE", "https://example.test/device"), default);

        calls.Should().Equal(
            ("browser", "https://example.test/browser"),
            ("CODE", "https://example.test/device"));
    }

    [Fact]
    public void FactoriesRejectIncompleteChallenges()
    {
        FluentActions.Invoking(() => AccountChallenge.DeviceCode("", "https://example.test"))
            .Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => AccountChallenge.Browser(""))
            .Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => AccountChallenge.ApiKey(" "))
            .Should().Throw<ArgumentException>();
    }

    private sealed class ShapeProvider(AccountChallengeKind kind) : IAccountProvider
    {
        public string Id => "shape";

        public string DisplayName => "Shape";

        public IReadOnlyCollection<string> Capabilities => [$"shape:{kind}"];

        public async Task<AccountLoginResult> LoginAsync(
            AccountLoginRequest request,
            CancellationToken ct = default)
        {
            switch (kind)
            {
                case AccountChallengeKind.DeviceCode:
                    await request.PresentChallenge(
                        AccountChallenge.DeviceCode(
                            "ABCD-EFGH", "https://example.test/device"), ct);
                    break;
                case AccountChallengeKind.BrowserUri:
                    await request.PresentChallenge(
                        AccountChallenge.Browser("https://example.test/authorize"), ct);
                    break;
                case AccountChallengeKind.Credentials:
                    await request.PresentChallenge(
                        AccountChallenge.Credentials("Enter account credentials"), ct);
                    if (request.AskCredentials is null)
                        throw new AccountProviderException("prompt-missing", "No prompt.");
                    await request.AskCredentials(
                        new AccountCredentialRequest(Id), ct);
                    break;
                case AccountChallengeKind.ApiKey:
                    await request.PresentChallenge(
                        AccountChallenge.ApiKey("Test API key", "Paste the key"), ct);
                    if (request.AskSecret is null)
                        throw new AccountProviderException("prompt-missing", "No prompt.");
                    await request.AskSecret("Test API key", null, ct);
                    break;
                case AccountChallengeKind.None:
                    break;
                default:
                    throw new ArgumentOutOfRangeException();
            }

            return new AccountLoginResult(
                new AccountDraft(kind.ToString(), kind.ToString()));
        }

        public Task<AccountLoginResult> RefreshAsync(
            Account account,
            AccountCredential current,
            CancellationToken ct = default) =>
            Task.FromResult(new AccountLoginResult(
                new AccountDraft(account.Username, account.Username),
                current));
    }
}

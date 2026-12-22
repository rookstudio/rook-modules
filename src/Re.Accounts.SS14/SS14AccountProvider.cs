using Re.Accounts;

namespace Re.Accounts.SS14;

/// <summary>The official SS14 account provider. Credentials always come from the account
/// surface's provider-neutral prompt: this provider never reads a process-wide environment
/// variable or keeps a token in memory after the login result is projected.</summary>
public sealed class SS14AccountProvider(SS14AuthClient auth)
    : IAccountProvider, IAccountSessionProvider
{
    /// <summary>Provider id used by account records created by this provider.</summary>
    public const string ProviderId = SS14AuthClient.ProviderId;

    /// <summary>The launch session material name derived from the SS14 access token.</summary>
    public const string AccessTokenMaterial = "access-token";

    /// <summary>The capability this provider issues for launching the client with an official
    /// SS14 session.</summary>
    public const string GameSessionCapability = SS14AuthClient.Capability;

    /// <inheritdoc />
    public string Id => ProviderId;

    /// <inheritdoc />
    public string DisplayName => "Space Station 14";

    /// <inheritdoc />
    public IReadOnlyCollection<string> Capabilities => [GameSessionCapability];

    /// <inheritdoc />
    public async Task<AccountLoginResult> LoginAsync(
        AccountLoginRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!string.IsNullOrWhiteSpace(request.Name))
        {
            throw new AccountProviderException(
                "invalid-name", "--name is only valid for offline accounts.");
        }
        if (request.AskCredentials is null)
        {
            throw new AccountProviderException(
                "interactive-login-required",
                "SS14 sign-in needs an interactive credential prompt. Run: rl account login ss14");
        }
        var credentials = await request.AskCredentials(
            new AccountCredentialRequest(
                Id,
                DefaultUsername: null,
                RequiresUsername: true,
                RequiresPassword: true,
                RequiresTotp: false,
                Message: "SS14 account credentials"),
            ct).ConfigureAwait(false);
        if (credentials is null || string.IsNullOrWhiteSpace(credentials.Username)
            || string.IsNullOrEmpty(credentials.Password))
        {
            throw new AccountProviderException(
                "login-cancelled", "SS14 sign-in was cancelled or received no credentials.");
        }
        try
        {
            return await AuthenticateAsync(
                credentials.Username,
                credentials.Password,
                credentials.Totp,
                ct).ConfigureAwait(false);
        }
        catch (AccountProviderException exception) when (
            exception.Code == "ss14.auth-tfa-required" && request.AskSecret is not null)
        {
            var code = await request.AskSecret(
                "SS14 two-factor code",
                "The account requires a current authenticator code.",
                ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(code))
            {
                throw new AccountProviderException(
                    "login-cancelled", "SS14 two-factor authentication was cancelled.", exception);
            }
            return await AuthenticateAsync(
                credentials.Username,
                credentials.Password,
                code,
                ct).ConfigureAwait(false);
        }
    }

    /// <summary>Authenticates explicit credentials through the provider's single sign-in path and
    /// projects the session into the provider-neutral result. Interactive login and the direct
    /// <c>ss14 account add</c> surface both delegate here; errors keep the stable SS14 codes so a
    /// caller can prompt for a two-factor code when the server requires one.</summary>
    public async Task<AccountLoginResult> AuthenticateAsync(
        string username,
        string password,
        string? tfaCode = null,
        CancellationToken ct = default)
    {
        var session = await auth.AuthenticateAsync(username, password, tfaCode, ct)
            .ConfigureAwait(false);
        return ToResult(session);
    }

    /// <inheritdoc />
    public async Task<AccountLoginResult> RefreshAsync(
        Account account,
        AccountCredential current,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(current);
        var session = await auth.RefreshAsync(
            current.AccessToken,
            account.Username,
            account.ProfileId,
            ct).ConfigureAwait(false);
        return ToResult(session);
    }

    /// <inheritdoc />
    public Task<AccountSessionResult> CreateSessionAsync(
        Account account,
        string accessToken,
        AccountSessionRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(request);
        if (!string.Equals(
                request.Capability,
                GameSessionCapability,
                StringComparison.Ordinal))
        {
            throw new AccountProviderException(
                "capability-unavailable",
                $"SS14 does not derive '{request.Capability}' material.");
        }
        if (string.IsNullOrWhiteSpace(accessToken))
        {
            throw new AccountProviderException(
                "credential-missing", "The SS14 account has no access token. Sign in again.");
        }
        return Task.FromResult(new AccountSessionResult(
            [new AccountSessionValue(AccessTokenMaterial, accessToken)]));
    }

    /// <summary>Projects a session into the provider-neutral account draft and secret bundle.</summary>
    public static AccountLoginResult ToResult(SS14AuthSession session) => new(
        new AccountDraft(
            session.UserId,
            session.Username,
            session.UserId,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["ss14:user-id"] = session.UserId,
                ["ss14:name"] = session.Username,
            },
            session.ExpireTime),
        new AccountCredential
        {
            AccessToken = session.Token,
        });
}

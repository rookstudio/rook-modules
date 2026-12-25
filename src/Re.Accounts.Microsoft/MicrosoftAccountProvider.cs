using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Re.Accounts;
using ReLib.Auth.Abstractions;
using ReLib.Auth.Microsoft;
using ReLib.Auth.Microsoft.DeviceCodeFlow;
using ReLib.Auth.Microsoft.XboxLive;

namespace Re.Accounts.Microsoft;

/// <summary>Microsoft/Xbox provider. It issues the official Minecraft Java session proof and the
/// provider-neutral game session material, while the account record stays provider-neutral.</summary>
public sealed class MicrosoftAccountProvider(HttpClient http, string clientId)
    : IAccountProvider, IAccountSessionProvider
{
    /// <summary>Provider id used by account records created by this provider.</summary>
    public const string ProviderId = "microsoft";

    /// <summary>Official Minecraft Java session and licence proof capability.</summary>
    public const string JavaSessionCapability = "minecraft:java-session";

    /// <summary>Generic Minecraft launch session material capability.</summary>
    public const string GameSessionCapability = "minecraft:game-session";

    private static readonly Uri TokenEndpoint = new(
        "https://login.microsoftonline.com/consumers/oauth2/v2.0/token");
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <inheritdoc />
    public string Id => ProviderId;

    /// <inheritdoc />
    public string DisplayName => "Microsoft";

    /// <inheritdoc />
    public IReadOnlyCollection<string> Capabilities =>
        [JavaSessionCapability, GameSessionCapability, "minecraft:client-download"];

    /// <inheritdoc />
    public async Task<AccountLoginResult> LoginAsync(
        AccountLoginRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Name is not null)
            throw new AccountProviderException(
                "invalid-name", "--name is only valid for offline accounts.");

        var challenge = new TaskCompletionSource<(string Code, string Uri)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var polling = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var authenticator = new MicrosoftAuthenticator(
            http,
            clientId,
            (code, uri) => challenge.TrySetResult((code, uri)));
        var authentication = authenticator.AuthenticateAsync(
            AuthenticateMode.Interactive,
            polling.Token);

        await Task.WhenAny(challenge.Task, authentication);
        if (challenge.Task.IsCompleted)
        {
            var (code, uri) = await challenge.Task;
            try
            {
                await request.PresentChallenge(
                    AccountChallenge.DeviceCode(code, uri),
                    polling.Token);
            }
            catch
            {
                polling.Cancel();
                await ObserveFailureAsync(authentication);
                throw;
            }
        }

        try
        {
            return FromSession(await authentication);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException exception)
        {
            throw new AccountProviderException(
                "timeout",
                "Microsoft sign-in timed out. Start a new device-code login.",
                exception);
        }
        catch (HttpRequestException exception)
        {
            throw new AccountProviderException(
                "unreachable",
                $"The Microsoft authentication service could not be reached: {exception.Message}",
                exception);
        }
        catch (AuthenticationException exception)
        {
            throw new AccountProviderException(
                "authentication-failed",
                $"Microsoft sign-in did not complete: {exception.Message}",
                exception);
        }
        catch (AccountProviderException)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw new AccountProviderException(
                "internal-failure", "Microsoft sign-in could not be completed safely.", exception);
        }
    }

    /// <inheritdoc />
    public async Task<AccountLoginResult> RefreshAsync(
        Account account,
        AccountCredential current,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(current);
        if (string.IsNullOrWhiteSpace(current.RefreshToken))
        {
            throw new AccountProviderException(
                "refresh-unavailable", "The Microsoft session does not contain a refresh token.");
        }

        try
        {
            var oauth = await RefreshMicrosoftTokenAsync(current.RefreshToken, ct);
            var exchanger = new XboxLiveTokenExchanger(http);
            var xbox = await exchanger.AuthenticateWithXboxAsync(oauth.AccessToken, ct);
            var xsts = await exchanger.AuthorizeWithXstsAsync(xbox.Token, ct);
            var minecraft = await exchanger.LoginWithXboxAsync(xsts, ct);
            var profile = await exchanger.GetProfileAsync(minecraft.AccessToken, ct);
            if (string.IsNullOrWhiteSpace(profile.Id))
            {
                throw new AccountProviderException(
                    "refresh-incomplete",
                    "Microsoft returned no profile id for the refreshed account. Sign in again.");
            }
            if (string.IsNullOrWhiteSpace(profile.Name))
            {
                throw new AccountProviderException(
                    "refresh-incomplete",
                    "Microsoft returned no username for the refreshed account. Sign in again.");
            }

            return new AccountLoginResult(
                new AccountDraft(
                    profile.Id,
                    profile.Name,
                    profile.Id,
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["minecraft:java"] = profile.Id,
                        ["minecraft:name"] = profile.Name,
                    },
                    DateTimeOffset.UtcNow.AddSeconds(minecraft.ExpiresIn)),
                new AccountCredential
                {
                    AccessToken = minecraft.AccessToken,
                    RefreshToken = string.IsNullOrWhiteSpace(oauth.RefreshToken)
                        ? current.RefreshToken
                        : oauth.RefreshToken,
                });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException exception)
        {
            throw new AccountProviderException(
                "timeout", "The Microsoft refresh did not finish in time.", exception);
        }
        catch (AccountProviderException)
        {
            throw;
        }
        catch (HttpRequestException exception)
        {
            throw new AccountProviderException(
                "unreachable",
                $"The Microsoft authentication service could not be reached: {exception.Message}",
                exception);
        }
        catch (AuthenticationException exception)
        {
            throw new AccountProviderException(
                "refresh-failed",
                $"The Microsoft account could not be refreshed: {exception.Message}",
                exception);
        }
        catch (Exception exception)
        {
            throw new AccountProviderException(
                "refresh-failed", "The Microsoft account could not be refreshed.", exception);
        }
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
        if (!string.Equals(request.Capability, JavaSessionCapability, StringComparison.Ordinal)
            && !string.Equals(request.Capability, GameSessionCapability, StringComparison.Ordinal))
        {
            throw new AccountProviderException(
                "capability-unavailable",
                $"Microsoft does not derive '{request.Capability}' material.");
        }
        if (string.IsNullOrWhiteSpace(accessToken))
        {
            throw new AccountProviderException(
                "credential-missing", "The Microsoft account has no access token. Sign in again.");
        }
        if (string.IsNullOrWhiteSpace(account.Username))
        {
            throw new AccountProviderException(
                "session-incomplete", "The Microsoft account has no username. Sign in again.");
        }

        var profile = account.Profiles?.GetValueOrDefault("minecraft:java");
        var candidate = string.IsNullOrWhiteSpace(profile) ? account.ProfileId : profile;
        if (string.IsNullOrWhiteSpace(candidate) || !Guid.TryParse(candidate, out var uuid))
        {
            throw new AccountProviderException(
                "session-incomplete",
                $"Account '{account.Id}' has no valid Minecraft profile UUID. Sign in again.");
        }

        return Task.FromResult(new AccountSessionResult(
        [
            new AccountSessionValue("username", account.Username, Secret: false),
            new AccountSessionValue("uuid", uuid.ToString(), Secret: false),
            new AccountSessionValue("user-type", "msa", Secret: false),
            new AccountSessionValue("access-token", accessToken),
        ]));
    }

    private static AccountLoginResult FromSession(AuthSession session) =>
        new(
            new AccountDraft(
                session.Uuid,
                session.Username,
                session.Uuid,
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["minecraft:java"] = session.Uuid,
                    ["minecraft:name"] = session.Username,
                },
                session.ExpiryUtc),
            new AccountCredential
            {
                AccessToken = session.AccessToken,
                RefreshToken = session.RefreshToken,
            });

    private async Task<OAuthTokenResponse> RefreshMicrosoftTokenAsync(
        string refreshToken,
        CancellationToken ct)
    {
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["refresh_token"] = refreshToken,
            ["grant_type"] = "refresh_token",
            ["scope"] = "XboxLive.signin offline_access",
        });
        using var response = await http.PostAsync(TokenEndpoint, content, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
        {
            var detail = OAuthError(body);
            throw new AccountProviderException(
                response.StatusCode == HttpStatusCode.TooManyRequests
                    ? "rate-limited"
                    : "refresh-rejected",
                $"Microsoft rejected the refresh token: HTTP {(int)response.StatusCode}"
                + (detail is null ? "." : $" ({detail})."));
        }

        try
        {
            return JsonSerializer.Deserialize<OAuthTokenResponse>(body, JsonOptions)
                ?? throw new JsonException("The token response was empty.");
        }
        catch (JsonException exception)
        {
            throw new AccountProviderException(
                "refresh-failed", "Microsoft returned an unreadable token response.", exception);
        }
    }

    private static string? OAuthError(string body)
    {
        try
        {
            var error = JsonSerializer.Deserialize<OAuthErrorResponse>(body, JsonOptions);
            if (!string.IsNullOrWhiteSpace(error?.Error))
            {
                return string.IsNullOrWhiteSpace(error.ErrorDescription)
                    ? error.Error
                    : $"{error.Error}: {error.ErrorDescription}";
            }
        }
        catch (JsonException)
        {
            // A non-JSON error body is not echoed: it may contain transport details or secrets.
        }
        return null;
    }

    private static async Task ObserveFailureAsync(Task authentication)
    {
        try
        {
            await authentication;
        }
        catch
        {
            // The presentation failure remains the operation's primary failure.
        }
    }

    private sealed record OAuthTokenResponse
    {
        [JsonPropertyName("access_token")]
        public required string AccessToken { get; init; }

        [JsonPropertyName("refresh_token")]
        public string? RefreshToken { get; init; }
    }

    private sealed record OAuthErrorResponse
    {
        [JsonPropertyName("error")]
        public string? Error { get; init; }

        [JsonPropertyName("error_description")]
        public string? ErrorDescription { get; init; }
    }
}

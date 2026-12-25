using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Re.Accounts;
using ReLib.Auth.Abstractions;
using ReLib.Auth.ElyBy;

namespace Re.Accounts.ElyBy;

/// <summary>Ely.by provider. It issues OAuth-backed account credentials and the generic Minecraft
/// launch session material.</summary>
public sealed class ElyByAccountProvider(HttpClient http, string clientId)
    : IAccountProvider, IAccountSessionProvider
{
    /// <summary>Provider id used by account records created by this provider.</summary>
    public const string ProviderId = "elyby";

    /// <summary>Generic Minecraft launch session material capability.</summary>
    public const string GameSessionCapability = "minecraft:game-session";

    private static readonly Uri TokenEndpoint = new("https://account.ely.by/api/oauth2/v1/token");
    private static readonly Uri ProfileEndpoint = new("https://account.ely.by/api/account/v1/info");
    private const string Scope = "account_info minecraft_server_session offline_access";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <inheritdoc />
    public string Id => ProviderId;

    /// <inheritdoc />
    public string DisplayName => "Ely.by";

    /// <inheritdoc />
    public IReadOnlyCollection<string> Capabilities => [GameSessionCapability, "minecraft:client-download"];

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
        var authenticator = new ElyByAuthenticator(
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
                "Ely.by sign-in timed out. Start a new device-code login.",
                exception);
        }
        catch (HttpRequestException exception)
        {
            throw new AccountProviderException(
                "unreachable",
                $"The Ely.by authentication service could not be reached: {exception.Message}",
                exception);
        }
        catch (AuthenticationException exception)
        {
            throw new AccountProviderException(
                "authentication-failed",
                $"Ely.by sign-in did not complete: {exception.Message}",
                exception);
        }
        catch (AccountProviderException)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw new AccountProviderException(
                "internal-failure", "Ely.by sign-in could not be completed safely.", exception);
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
                "refresh-unavailable", "The Ely.by session does not contain a refresh token.");
        }

        try
        {
            var oauth = await RefreshElyByTokenAsync(current.RefreshToken, ct);
            var profile = await FetchProfileAsync(oauth.AccessToken, ct);
            // A refresh must not invent an identity. The old fallback used the numeric account id
            // as a UUID and "Unknown" as a name, which then failed every Minecraft UUID consumer.
            var profileId = profile.Uuid?.Trim();
            if (string.IsNullOrWhiteSpace(profileId))
            {
                throw new AccountProviderException(
                    "refresh-incomplete",
                    "Ely.by returned no UUID for the refreshed profile. Sign in again.");
            }
            var username = profile.Username?.Trim();
            if (string.IsNullOrWhiteSpace(username))
            {
                throw new AccountProviderException(
                    "refresh-incomplete",
                    "Ely.by returned no username for the refreshed profile. Sign in again.");
            }

            return new AccountLoginResult(
                new AccountDraft(
                    profileId,
                    username,
                    profileId,
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["minecraft:java"] = profileId,
                        ["minecraft:name"] = username,
                    },
                    oauth.ExpiresIn is { } expiresIn
                        ? DateTimeOffset.UtcNow.AddSeconds(expiresIn)
                        : null),
                new AccountCredential
                {
                    AccessToken = oauth.AccessToken,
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
                "timeout", "The Ely.by refresh did not finish in time.", exception);
        }
        catch (AccountProviderException)
        {
            throw;
        }
        catch (HttpRequestException exception)
        {
            throw new AccountProviderException(
                "unreachable",
                $"The Ely.by authentication service could not be reached: {exception.Message}",
                exception);
        }
        catch (AuthenticationException exception)
        {
            throw new AccountProviderException(
                "refresh-failed", $"The Ely.by account could not be refreshed: {exception.Message}",
                exception);
        }
        catch (Exception exception)
        {
            throw new AccountProviderException(
                "refresh-failed", "The Ely.by account could not be refreshed.", exception);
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
        if (!string.Equals(request.Capability, GameSessionCapability, StringComparison.Ordinal))
        {
            throw new AccountProviderException(
                "capability-unavailable",
                $"Ely.by does not derive '{request.Capability}' material.");
        }
        if (string.IsNullOrWhiteSpace(accessToken))
        {
            throw new AccountProviderException(
                "credential-missing", "The Ely.by account has no access token. Sign in again.");
        }
        if (string.IsNullOrWhiteSpace(account.Username))
        {
            throw new AccountProviderException(
                "session-incomplete", "The Ely.by account has no username. Sign in again.");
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
            new AccountSessionValue("user-type", "elyby", Secret: false),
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

    private async Task<OAuthTokenResponse> RefreshElyByTokenAsync(
        string refreshToken,
        CancellationToken ct)
    {
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken,
            ["scope"] = Scope,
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
                $"Ely.by rejected the refresh token: HTTP {(int)response.StatusCode}"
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
                "refresh-failed", "Ely.by returned an unreadable token response.", exception);
        }
    }

    private async Task<ElyByProfileResponse> FetchProfileAsync(
        string accessToken,
        CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, ProfileEndpoint);
        request.Headers.Authorization = new("Bearer", accessToken);
        using var response = await http.SendAsync(request, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new AccountProviderException(
                "profile-unavailable",
                $"Ely.by profile request failed: HTTP {(int)response.StatusCode}.");
        }

        try
        {
            return JsonSerializer.Deserialize<ElyByProfileResponse>(body, JsonOptions)
                ?? throw new JsonException("The profile response was empty.");
        }
        catch (JsonException exception)
        {
            throw new AccountProviderException(
                "refresh-failed", "Ely.by returned an unreadable profile response.", exception);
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

        [JsonPropertyName("expires_in")]
        public int? ExpiresIn { get; init; }
    }

    private sealed record OAuthErrorResponse
    {
        [JsonPropertyName("error")]
        public string? Error { get; init; }

        [JsonPropertyName("error_description")]
        public string? ErrorDescription { get; init; }
    }

    private sealed record ElyByProfileResponse
    {
        [JsonPropertyName("id")]
        public int Id { get; init; }

        [JsonPropertyName("username")]
        public string? Username { get; init; }

        [JsonPropertyName("uuid")]
        public string? Uuid { get; init; }
    }
}

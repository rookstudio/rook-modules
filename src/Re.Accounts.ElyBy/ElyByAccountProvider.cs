using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Re.Accounts;
using ReLib.Auth.Abstractions;
using ReLib.Auth.ElyBy;

namespace Re.Accounts.ElyBy;

/// <summary>Ely.by provider. It issues a Minecraft Java session capability for Java profiles; it is
/// intentionally not required by other games or by offline Sunrise play.</summary>
public sealed class ElyByAccountProvider(HttpClient http, string clientId) : IAccountProvider
{
    private static readonly Uri TokenEndpoint = new("https://account.ely.by/api/oauth2/v1/token");
    private static readonly Uri ProfileEndpoint = new("https://account.ely.by/api/account/v1/info");
    private const string Scope = "account_info minecraft_server_session offline_access";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <inheritdoc />
    public string Id => AccountProviders.ElyBy;

    /// <inheritdoc />
    public string DisplayName => "Ely.by";

    /// <inheritdoc />
    public IReadOnlyCollection<string> Capabilities => ["minecraft:elyby-session"];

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
                await request.PresentChallenge(code, uri, polling.Token);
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
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (HttpRequestException exception)
        {
            throw new AccountProviderException(
                "unreachable", "The Ely.by authentication service could not be reached.", exception);
        }
        catch (AuthenticationException exception)
        {
            throw new AccountProviderException(
                "authentication-failed",
                "Ely.by sign-in did not complete. Start a new device-code login.",
                exception);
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
            var profileId = profile.Uuid
                ?? profile.Id.ToString(CultureInfo.InvariantCulture);
            var username = profile.Username ?? "Unknown";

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
        catch (HttpRequestException exception)
        {
            throw new AccountProviderException(
                "unreachable", "The Ely.by authentication service could not be reached.", exception);
        }
        catch (Exception exception)
        {
            throw new AccountProviderException(
                "refresh-failed", "The Ely.by account could not be refreshed.", exception);
        }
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
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<OAuthTokenResponse>(JsonOptions, ct)
            ?? throw new JsonException("The token response was empty.");
    }

    private async Task<ElyByProfileResponse> FetchProfileAsync(
        string accessToken,
        CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, ProfileEndpoint);
        request.Headers.Authorization = new("Bearer", accessToken);
        using var response = await http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<ElyByProfileResponse>(JsonOptions, ct)
            ?? throw new JsonException("The profile response was empty.");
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

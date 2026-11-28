using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Re.Accounts;
using ReLib.Auth.Abstractions;
using ReLib.Auth.Microsoft;
using ReLib.Auth.Microsoft.DeviceCodeFlow;
using ReLib.Auth.Microsoft.XboxLive;

namespace Re.Accounts.Microsoft;

/// <summary>Microsoft/Xbox provider. It can issue a Minecraft Java session capability, but the
/// account record stays provider-neutral and is also usable by another game that asks for the same
/// capability.</summary>
public sealed class MicrosoftAccountProvider(HttpClient http, string clientId) : IAccountProvider
{
    private static readonly Uri TokenEndpoint = new(
        "https://login.microsoftonline.com/consumers/oauth2/v2.0/token");
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <inheritdoc />
    public string Id => AccountProviders.Microsoft;

    /// <inheritdoc />
    public string DisplayName => "Microsoft";

    /// <inheritdoc />
    public IReadOnlyCollection<string> Capabilities => ["minecraft:java-session"];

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
                "unreachable", "The Microsoft authentication service could not be reached.", exception);
        }
        catch (AuthenticationException exception)
        {
            throw new AccountProviderException(
                "authentication-failed",
                "Microsoft sign-in did not complete. Start a new device-code login.",
                exception);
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
        catch (HttpRequestException exception)
        {
            throw new AccountProviderException(
                "unreachable", "The Microsoft authentication service could not be reached.", exception);
        }
        catch (Exception exception)
        {
            throw new AccountProviderException(
                "refresh-failed", "The Microsoft account could not be refreshed.", exception);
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
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<OAuthTokenResponse>(JsonOptions, ct)
            ?? throw new JsonException("The token response was empty.");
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
}

using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Re.Accounts;

namespace Re.Accounts.Hytale;

/// <summary>The official Hytale account provider. It runs the launcher's authorization-code PKCE
/// flow against the loopback redirect, maps the account's game profiles to provider-neutral
/// metadata and keeps only access and refresh tokens in the credential bundle.</summary>
public sealed class HytaleAccountProvider : IAccountProvider, IAccountSessionProvider
{
    /// <summary>The capability this provider issues for launching the client with an official session.</summary>
    public const string GameSessionCapability = "hytale:game-session";

    /// <summary>Provider id used by account records created by this provider.</summary>
    public const string ProviderId = "hytale";

    private static readonly TimeSpan DefaultAuthorizationTimeout = TimeSpan.FromMinutes(15);

    private static readonly Uri AuthorizationUri = new("https://oauth.accounts.hytale.com/oauth2/auth");
    private static readonly Uri TokenUri = new("https://oauth.accounts.hytale.com/oauth2/token");
    private static readonly Uri SessionUri = new("https://sessions.hytale.com/game-session/new");

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly HttpClient _http;
    private readonly IHytaleAuthorizationReceiver? _receiver;
    private readonly HytaleLauncherHeaders _headers;
    private readonly TimeSpan _authorizationTimeout;

    /// <summary>Creates the provider. <paramref name="receiver"/> is a test seam; when omitted a
    /// loopback <see cref="HttpListener"/> is created for each sign-in.</summary>
    public HytaleAccountProvider(
        HttpClient http,
        IHytaleAuthorizationReceiver? receiver = null,
        HytaleLauncherHeaders? headers = null,
        TimeSpan? authorizationTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(http);
        _http = http;
        _receiver = receiver;
        _headers = headers ?? new HytaleLauncherHeaders(http);
        _authorizationTimeout = authorizationTimeout ?? DefaultAuthorizationTimeout;
    }

    /// <inheritdoc />
    public string Id => ProviderId;

    /// <inheritdoc />
    public string DisplayName => "Hytale";

    /// <inheritdoc />
    public IReadOnlyCollection<string> Capabilities => [GameSessionCapability];

    /// <inheritdoc />
    public async Task<AccountLoginResult> LoginAsync(
        AccountLoginRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Name is not null)
        {
            throw new AccountProviderException(
                "invalid-name", "--name is only valid for offline accounts.");
        }

        var receiver = _receiver ?? new LoopbackHytaleAuthorizationReceiver();
        try
        {
            await receiver.StartAsync(ct).ConfigureAwait(false);

            var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
            var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
            var state = Base64Url(RandomNumberGenerator.GetBytes(32));
            var redirectUri = RedirectUri(receiver.Port);
            var encodedState = EncodeState(state, receiver.Port);
            var authorizationUri = BuildAuthorizationUri(challenge, redirectUri, encodedState);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(_authorizationTimeout);

            string code;
            try
            {
                await request.PresentChallenge(
                    AccountChallenge.Browser(authorizationUri.AbsoluteUri),
                    timeout.Token).ConfigureAwait(false);
                code = await receiver
                    .WaitForCodeAsync(encodedState, timeout.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new AccountProviderException(
                    "timeout", "Hytale sign-in timed out. Start a new sign-in.");
            }

            var tokens = await ExchangeAsync(
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["grant_type"] = "authorization_code",
                    ["code"] = code,
                    ["redirect_uri"] = redirectUri,
                    ["client_id"] = HytaleLauncherHeaders.ClientId,
                    ["code_verifier"] = verifier,
                },
                "authorization-failed",
                ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(tokens.AccessToken))
            {
                throw new AccountProviderException(
                    "authorization-failed", "Hytale returned no access token. Start a new sign-in.");
            }

            var data = await ReadLauncherDataAsync(tokens.AccessToken, ct).ConfigureAwait(false);
            return BuildResult(data, tokens, fallbackRefresh: null, "no-profile");
        }
        catch (AccountProviderException)
        {
            throw;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException exception)
        {
            throw new AccountProviderException(
                "unreachable", "The Hytale account service could not be reached.", exception);
        }
        catch (Exception exception) when (exception is HttpListenerException or SocketException)
        {
            throw new AccountProviderException(
                "unreachable", "The Hytale sign-in callback could not listen locally.", exception);
        }
        catch (JsonException exception)
        {
            throw new AccountProviderException(
                "authorization-failed",
                "Hytale returned an unreadable authentication response.",
                exception);
        }
        catch (Exception exception)
        {
            throw new AccountProviderException(
                "authorization-failed", "Hytale sign-in could not be completed.", exception);
        }
        finally
        {
            if (_receiver is null)
                await receiver.DisposeAsync().ConfigureAwait(false);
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
                "refresh-incomplete", "The Hytale session does not contain a refresh token.");
        }

        var expectedUuid = BoundUuid(account)
            ?? throw new AccountProviderException(
                "refresh-incomplete",
                $"Account '{account.Id}' has no bound Hytale profile. Sign in again.");

        try
        {
            var tokens = await ExchangeAsync(
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["grant_type"] = "refresh_token",
                    ["refresh_token"] = current.RefreshToken,
                    ["client_id"] = HytaleLauncherHeaders.ClientId,
                },
                "refresh-incomplete",
                ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(tokens.AccessToken))
            {
                throw new AccountProviderException(
                    "refresh-incomplete", "Hytale returned no access token. Sign in again.");
            }

            var data = await ReadLauncherDataAsync(tokens.AccessToken, ct).ConfigureAwait(false);
            var profile = FirstProfile(data)
                ?? throw new AccountProviderException(
                    "refresh-incomplete", "Hytale returned no game profile. Sign in again.");
            if (!SameUuid(expectedUuid, profile.Uuid!))
            {
                throw new AccountProviderException(
                    "identity-mismatch",
                    $"Hytale returned profile '{profile.Uuid}', but account '{account.Id}' is bound "
                    + $"to '{expectedUuid}'. Sign in again.");
            }

            return BuildResult(data, tokens, current.RefreshToken, "refresh-incomplete");
        }
        catch (AccountProviderException)
        {
            throw;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException exception)
        {
            throw new AccountProviderException(
                "unreachable", "The Hytale account service could not be reached.", exception);
        }
        catch (JsonException exception)
        {
            throw new AccountProviderException(
                "refresh-incomplete", "Hytale returned an unreadable refresh response.", exception);
        }
        catch (Exception exception)
        {
            throw new AccountProviderException(
                "refresh-incomplete", "The Hytale session could not be refreshed.", exception);
        }
    }

    /// <inheritdoc />
    public async Task<AccountSessionResult> CreateSessionAsync(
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
                $"Hytale does not derive '{request.Capability}' material.");
        }
        if (string.IsNullOrWhiteSpace(accessToken))
        {
            throw new AccountProviderException(
                "credential-missing", "The Hytale account has no access token. Sign in again.");
        }

        try
        {
            return await RequestSessionAsync(account, accessToken, ct).ConfigureAwait(false);
        }
        catch (AccountProviderException)
        {
            throw;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException exception)
        {
            throw new AccountProviderException(
                "unreachable", "The Hytale session service could not be reached.", exception);
        }
        catch (JsonException exception)
        {
            throw new AccountProviderException(
                "session-incomplete",
                "Hytale returned an unreadable game session.",
                exception);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            throw new AccountProviderException(
                "session-failed", "Hytale could not create a game session.", exception);
        }
    }

    private async Task<AccountSessionResult> RequestSessionAsync(
        Account account,
        string accessToken,
        CancellationToken ct)
    {
        var uuid = BoundUuid(account)
            ?? throw new AccountProviderException(
                "no-profile", $"Account '{account.Id}' has no Hytale profile id.");

        using var http = new HttpRequestMessage(HttpMethod.Post, SessionUri);
        http.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        await _headers.ApplyAsync(http, ct).ConfigureAwait(false);
        http.Content = new StringContent(
            JsonSerializer.Serialize(new SessionRequest(uuid), JsonOptions),
            Encoding.UTF8,
            "application/json");

        using var response = await _http.SendAsync(http, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new AccountProviderException(
                "session-refused",
                $"Hytale refused the game session (HTTP {(int)response.StatusCode}).");
        }

        var payload = await DeserializeAsync<GameSessionPayload>(response, ct)
            .ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(payload?.IdentityToken)
            || string.IsNullOrWhiteSpace(payload.SessionToken))
        {
            throw new AccountProviderException(
                "session-incomplete", "Hytale returned an incomplete game session.");
        }

        return new AccountSessionResult(
            [
                new AccountSessionValue("identity-token", payload.IdentityToken),
                new AccountSessionValue("session-token", payload.SessionToken),
            ],
            ParseExpiry(payload.ExpiresAt));
    }

    private async Task<TokenPayload> ExchangeAsync(
        Dictionary<string, string> form,
        string failureCode,
        CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, TokenUri)
        {
            Content = new FormUrlEncodedContent(form),
        };
        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            // Never echo the response body: it may contain a token from a proxy or a test double.
            throw new AccountProviderException(
                failureCode,
                $"Hytale refused the token exchange (HTTP {(int)response.StatusCode}).");
        }

        var payload = await DeserializeAsync<TokenPayload>(response, ct).ConfigureAwait(false);
        return payload
            ?? throw new AccountProviderException(
                failureCode, "Hytale returned an empty token response.");
    }

    private async Task<LauncherDataPayload> ReadLauncherDataAsync(
        string accessToken,
        CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, HytaleLauncherHeaders.LauncherDataUri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        await _headers.ApplyAsync(request, ct).ConfigureAwait(false);

        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new AccountProviderException(
                "unreachable",
                $"Hytale refused the launcher data request (HTTP {(int)response.StatusCode}).");
        }

        var payload = await DeserializeAsync<LauncherDataPayload>(response, ct).ConfigureAwait(false);
        return payload
            ?? throw new AccountProviderException(
                "no-profile", "Hytale returned empty launcher data.");
    }

    private static AccountLoginResult BuildResult(
        LauncherDataPayload data,
        TokenPayload tokens,
        string? fallbackRefresh,
        string missingCode)
    {
        var profile = FirstProfile(data)
            ?? throw new AccountProviderException(
                missingCode, "The Hytale account has no game profile. Create one in the launcher.");

        var uuid = profile.Uuid!.Trim();
        var name = profile.Username!.Trim();
        var profiles = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["hytale:uuid"] = uuid,
            ["hytale:name"] = name,
            ["hytale:owner"] = data.Owner?.Trim() ?? string.Empty,
        };
        foreach (var entry in data.Profiles ?? [])
        {
            if (string.IsNullOrWhiteSpace(entry.Uuid) || string.IsNullOrWhiteSpace(entry.Username))
                continue;
            profiles[$"hytale:profile:{entry.Uuid.Trim()}"] = entry.Username.Trim();
        }

        var expiresIn = tokens.ExpiresIn is > 0 ? tokens.ExpiresIn : null;
        return new AccountLoginResult(
            new AccountDraft(
                uuid,
                name,
                uuid,
                profiles,
                expiresIn is { } seconds
                    ? DateTimeOffset.UtcNow.AddSeconds(seconds)
                    : null),
            new AccountCredential
            {
                AccessToken = tokens.AccessToken!,
                RefreshToken = string.IsNullOrWhiteSpace(tokens.RefreshToken)
                    ? fallbackRefresh
                    : tokens.RefreshToken,
            });
    }

    private static ProfilePayload? FirstProfile(LauncherDataPayload data) =>
        data.Profiles is { Count: > 0 } profiles
        && profiles[0] is { } profile
        && !string.IsNullOrWhiteSpace(profile.Uuid)
        && !string.IsNullOrWhiteSpace(profile.Username)
            ? profile
            : null;

    private static string? BoundUuid(Account account)
    {
        if (account.Profiles?.GetValueOrDefault("hytale:uuid") is { Length: > 0 } stored)
            return stored;
        return string.IsNullOrWhiteSpace(account.ProfileId) ? null : account.ProfileId;
    }

    private static bool SameUuid(string left, string right)
    {
        var a = left.Trim();
        var b = right.Trim();
        return Guid.TryParse(a, out var leftId) && Guid.TryParse(b, out var rightId)
            ? leftId == rightId
            : string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }

    private static DateTimeOffset? ParseExpiry(string? value) =>
        DateTimeOffset.TryParse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var parsed)
            ? parsed
            : null;

    private static Uri BuildAuthorizationUri(string challenge, string redirectUri, string state)
    {
        var query = string.Join(
            '&',
            "access_type=offline",
            $"client_id={Uri.EscapeDataString(HytaleLauncherHeaders.ClientId)}",
            $"code_challenge={Uri.EscapeDataString(challenge)}",
            "code_challenge_method=S256",
            $"redirect_uri={Uri.EscapeDataString(redirectUri)}",
            "response_type=code",
            $"scope={Uri.EscapeDataString("openid offline auth:launcher")}",
            $"state={Uri.EscapeDataString(state)}");
        return new Uri($"{AuthorizationUri}?{query}", UriKind.Absolute);
    }

    private static string RedirectUri(int port) =>
        $"http://127.0.0.1:{port}/authorization-callback";

    private static string EncodeState(string state, int port) =>
        Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(
            new StatePayload(state, port),
            JsonOptions));

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static async Task<T?> DeserializeAsync<T>(
        HttpResponseMessage response,
        CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await JsonSerializer
            .DeserializeAsync<T>(stream, JsonOptions, ct)
            .ConfigureAwait(false);
    }

    private sealed record StatePayload(
        [property: JsonPropertyName("state")] string State,
        [property: JsonPropertyName("port")] int Port);

    private sealed record TokenPayload(
        [property: JsonPropertyName("access_token")] string? AccessToken,
        [property: JsonPropertyName("refresh_token")] string? RefreshToken,
        [property: JsonPropertyName("expires_in")] int? ExpiresIn);

    private sealed record SessionRequest(
        [property: JsonPropertyName("uuid")] string Uuid);

    private sealed record GameSessionPayload(
        [property: JsonPropertyName("identityToken")] string? IdentityToken,
        [property: JsonPropertyName("sessionToken")] string? SessionToken,
        [property: JsonPropertyName("expiresAt")] string? ExpiresAt);

    private sealed record LauncherDataPayload(
        [property: JsonPropertyName("owner")] string? Owner,
        [property: JsonPropertyName("profiles")] IReadOnlyList<ProfilePayload>? Profiles);

    private sealed record ProfilePayload(
        [property: JsonPropertyName("uuid")] string? Uuid,
        [property: JsonPropertyName("username")] string? Username);
}

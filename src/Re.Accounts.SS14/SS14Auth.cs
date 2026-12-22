using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Re.Accounts;

namespace Re.Accounts.SS14;

/// <summary>Where the SS14 authentication services live. The fallback is the upstream mirror,
/// not a second account domain; an alternative auth ecosystem points both URLs at itself.</summary>
public sealed record SS14AuthOptions
{
    /// <summary>The primary auth base URL, ending in a slash.</summary>
    public string Url { get; init; } = "https://auth.spacestation14.com/";
    /// <summary>The optional fallback auth base URL.</summary>
    public string? FallbackUrl { get; init; } = "https://auth.fallback.spacestation14.com/";
}

/// <summary>One successful SS14 authentication.</summary>
public sealed record SS14AuthSession(
    string Token,
    string Username,
    string UserId,
    DateTimeOffset ExpireTime);

/// <summary>The SS14 auth API client. It implements only the documented launcher endpoints:
/// authenticate, refresh, ping and logout. Tokens are opaque and never logged.</summary>
public sealed class SS14AuthClient(HttpClient http, SS14AuthOptions? options = null)
{
    /// <summary>The stable account provider id.</summary>
    public const string ProviderId = "ss14";
    /// <summary>The account capability an SS14 session issues.</summary>
    public const string Capability = "ss14:session";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly HttpClient _http = http ?? throw new ArgumentNullException(nameof(http));
    private readonly SS14AuthOptions _options = options ?? new SS14AuthOptions();

    /// <summary>The auth base URL used in <c>ROBUST_AUTH_SERVER</c>.</summary>
    public string ServerUrl => WithSlash(_options.Url);

    /// <summary>Signs in with a username, password and optional TOTP code.</summary>
    public async Task<SS14AuthSession> AuthenticateAsync(
        string username,
        string password,
        string? tfaCode,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(username);
        ArgumentException.ThrowIfNullOrWhiteSpace(password);
        var body = new AuthenticateRequest(username.Trim(), password, NullIfBlank(tfaCode));
        var response = await SendAsync(
            HttpMethod.Post,
            "api/auth/authenticate",
            JsonContent(body),
            ct).ConfigureAwait(false);
        if (response is null)
            throw Unreachable();
        using (response)
        {
            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                var deny = await TryReadAsync<AuthenticateDeny>(response, ct).ConfigureAwait(false);
                throw Deny(deny);
            }
            if (!response.IsSuccessStatusCode)
                throw Protocol(response.StatusCode);
            var accepted = await TryReadAsync<AuthenticateResponse>(response, ct).ConfigureAwait(false)
                ?? throw Protocol(response.StatusCode);
            if (string.IsNullOrWhiteSpace(accepted.Token)
                || string.IsNullOrWhiteSpace(accepted.Username)
                || accepted.UserId == Guid.Empty)
            {
                throw Protocol(response.StatusCode);
            }
            return new SS14AuthSession(
                accepted.Token,
                accepted.Username,
                accepted.UserId.ToString(),
                accepted.ExpireTime);
        }
    }

    /// <summary>Refreshes an existing token. A 401 means the token is no longer valid; the caller
    /// must sign in again.</summary>
    public async Task<SS14AuthSession> RefreshAsync(
        string token,
        string? username = null,
        string? userId = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        var response = await SendAsync(
            HttpMethod.Post,
            "api/auth/refresh",
            JsonContent(new RefreshRequest(token)),
            ct).ConfigureAwait(false);
        if (response is null)
            throw Unreachable();
        using (response)
        {
            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                throw new AccountProviderException(
                    "ss14.auth-expired",
                    "The SS14 session expired; sign in again.");
            }
            if (!response.IsSuccessStatusCode)
                throw Protocol(response.StatusCode);
            var refreshed = await TryReadAsync<RefreshResponse>(response, ct).ConfigureAwait(false)
                ?? throw Protocol(response.StatusCode);
            if (string.IsNullOrWhiteSpace(refreshed.NewToken))
                throw Protocol(response.StatusCode);
            return new SS14AuthSession(
                refreshed.NewToken,
                username ?? string.Empty,
                userId ?? string.Empty,
                refreshed.ExpireTime);
        }
    }

    /// <summary>Checks whether a token is still accepted.</summary>
    public async Task<bool> PingAsync(string token, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        var response = await SendAsync(
            HttpMethod.Get,
            "api/auth/ping",
            request => request.Headers.Authorization = new("SS14Auth", token),
            ct).ConfigureAwait(false);
        if (response is null)
            throw Unreachable();
        using (response)
        {
            if (response.IsSuccessStatusCode)
                return true;
            if (response.StatusCode == HttpStatusCode.Unauthorized)
                return false;
            throw Protocol(response.StatusCode);
        }
    }

    /// <summary>Invalidates a token server-side. A network failure is reported, but the local
    /// account can still be removed.</summary>
    public async Task LogoutAsync(string token, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        var response = await SendAsync(
            HttpMethod.Post,
            "api/auth/logout",
            JsonContent(new LogoutRequest(token)),
            ct).ConfigureAwait(false);
        if (response is null)
            throw Unreachable();
        using (response)
        {
            if (!response.IsSuccessStatusCode)
                throw Protocol(response.StatusCode);
        }
    }

    private async Task<HttpResponseMessage?> SendAsync(
        HttpMethod method,
        string relative,
        HttpContent? content,
        CancellationToken ct)
    {
        var urls = new[] { _options.Url, _options.FallbackUrl }
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => new Uri(new Uri(WithSlash(value!)), relative))
            .Distinct()
            .ToArray();
        Exception? last = null;
        foreach (var uri in urls)
        {
            using var request = new HttpRequestMessage(method, uri) { Content = content };
            try
            {
                return await _http.SendAsync(request, ct).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is HttpRequestException
                or TaskCanceledException && !ct.IsCancellationRequested)
            {
                last = exception;
                // A request content instance cannot be reused after a retry; rebuild it.
                content = content is null ? null : await ReadContentAsync(content, ct).ConfigureAwait(false);
            }
        }
        _ = last;
        return null;
    }

    private async Task<HttpResponseMessage?> SendAsync(
        HttpMethod method,
        string relative,
        Action<HttpRequestMessage> configure,
        CancellationToken ct)
    {
        var urls = new[] { _options.Url, _options.FallbackUrl }
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => new Uri(new Uri(WithSlash(value!)), relative))
            .Distinct()
            .ToArray();
        foreach (var uri in urls)
        {
            using var request = new HttpRequestMessage(method, uri);
            configure(request);
            try
            {
                return await _http.SendAsync(request, ct).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is HttpRequestException
                or TaskCanceledException && !ct.IsCancellationRequested)
            {
                _ = exception;
            }
        }
        return null;
    }

    private static HttpContent JsonContent<T>(T value) => JsonContentFactory.Create(value);

    private static async Task<HttpContent> ReadContentAsync(HttpContent content, CancellationToken ct)
    {
        var bytes = await content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        var result = new ByteArrayContent(bytes);
        foreach (var header in content.Headers)
            result.Headers.TryAddWithoutValidation(header.Key, header.Value);
        return result;
    }

    private static async Task<T?> TryReadAsync<T>(
        HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<T>(Json, ct).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return default;
        }
    }

    private static AccountProviderException Deny(AuthenticateDeny? deny)
    {
        var code = deny?.Code;
        var message = code switch
        {
            "InvalidCredentials" => "The username or password is incorrect.",
            "AccountUnconfirmed" => "The SS14 account has not confirmed its email address.",
            "TfaRequired" => "Two-factor authentication is required; pass a current code.",
            "TfaInvalid" => "The two-factor authentication code is incorrect.",
            "AccountLocked" => "The SS14 account is locked.",
            _ => deny?.Errors is { Count: > 0 } errors
                ? string.Join(" ", errors)
                : "SS14 sign-in was refused.",
        };
        var stable = code switch
        {
            "InvalidCredentials" => "ss14.auth-invalid-credentials",
            "AccountUnconfirmed" => "ss14.auth-unconfirmed",
            "TfaRequired" => "ss14.auth-tfa-required",
            "TfaInvalid" => "ss14.auth-tfa-invalid",
            "AccountLocked" => "ss14.auth-locked",
            _ => "ss14.auth-refused",
        };
        return new AccountProviderException(stable, message);
    }

    private static AccountProviderException Unreachable() => new(
        "ss14.auth-unreachable",
        "The SS14 authentication service could not be reached.");

    private static AccountProviderException Protocol(HttpStatusCode code) => new(
        "ss14.auth-protocol",
        $"The SS14 authentication service returned an unexpected HTTP status {(int)code}.");

    private static string? NullIfBlank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string WithSlash(string value) =>
        value.Trim().EndsWith('/') ? value.Trim() : value.Trim() + "/";

    private sealed record AuthenticateRequest(string Username, string Password, string? TfaCode);

    private sealed record AuthenticateResponse(
        string Token,
        string Username,
        Guid UserId,
        DateTimeOffset ExpireTime);

    private sealed record AuthenticateDeny(IReadOnlyList<string>? Errors, string? Code);

    private sealed record RefreshRequest(string Token);

    private sealed record RefreshResponse(DateTimeOffset ExpireTime, string NewToken);

    private sealed record LogoutRequest(string Token);

    /// <summary>A tiny indirection keeps the generic JSON content creation out of the retry path
    /// while preserving one serializer policy.</summary>
    private static class JsonContentFactory
    {
        public static HttpContent Create<T>(T value) =>
            System.Net.Http.Json.JsonContent.Create(value, options: Json);
    }
}

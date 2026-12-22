using System.Text.Json;
using System.Text.Json.Serialization;

namespace Re.Accounts.Hytale;

/// <summary>The official launcher's request identity. Hytale rejects account and session calls that
/// do not look like the release launcher, so every account request carries this version and branch.
/// The version is fetched once and cached for six hours; an unavailable endpoint degrades to
/// <c>unknown</c> rather than blocking sign-in.</summary>
public sealed class HytaleLauncherHeaders
{
    /// <summary>The launcher branch this ecosystem pretends to be.</summary>
    public const string Branch = "release";

    /// <summary>The public launcher client id.</summary>
    public const string ClientId = "hytale-launcher";

    /// <summary>The version reported when the launcher metadata endpoint is unavailable.</summary>
    public const string UnknownVersion = "unknown";

    /// <summary>The endpoint publishing the current release launcher version.</summary>
    public static readonly Uri LauncherVersionUri = new(
        "https://launcher.hytale.com/version/release/launcher.json");

    /// <summary>The account-data endpoint with the launcher client id already applied.</summary>
    public static readonly Uri LauncherDataUri = new(
        "https://account-data.hytale.com/my-account/get-launcher-data?client_id=hytale-launcher");

    private static readonly TimeSpan CacheLifetime = TimeSpan.FromHours(6);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly HttpClient _http;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private string? _version;
    private DateTimeOffset _expiresAt;

    /// <summary>Creates the header source over the shared HTTP client.</summary>
    public HytaleLauncherHeaders(HttpClient http, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(http);
        _http = http;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Returns the cached launcher version, fetching it when the six-hour window expired.</summary>
    public async Task<string> VersionAsync(CancellationToken ct = default)
    {
        var now = _time.GetUtcNow();
        if (_version is { } cached && now < _expiresAt)
            return cached;

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            now = _time.GetUtcNow();
            if (_version is { } current && now < _expiresAt)
                return current;

            var fetched = await FetchVersionAsync(ct).ConfigureAwait(false);
            _version = fetched;
            // A transient failure must not pin "unknown" for six hours; retry soon.
            _expiresAt = _time.GetUtcNow().Add(
                string.Equals(fetched, UnknownVersion, StringComparison.Ordinal)
                    ? TimeSpan.FromMinutes(1)
                    : CacheLifetime);
            return _version;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Applies the launcher identity to one outgoing account request.</summary>
    public async Task ApplyAsync(HttpRequestMessage request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        Apply(request, await VersionAsync(ct).ConfigureAwait(false));
    }

    /// <summary>Applies a known launcher version without another metadata read.</summary>
    public static void Apply(HttpRequestMessage request, string version)
    {
        ArgumentNullException.ThrowIfNull(request);
        var value = string.IsNullOrWhiteSpace(version) ? UnknownVersion : version.Trim();
        request.Headers.Remove("User-Agent");
        request.Headers.Remove("x-hytale-launcher-version");
        request.Headers.Remove("x-hytale-launcher-branch");
        request.Headers.TryAddWithoutValidation("User-Agent", $"hytale-launcher/{value}");
        request.Headers.TryAddWithoutValidation("x-hytale-launcher-version", value);
        request.Headers.TryAddWithoutValidation("x-hytale-launcher-branch", Branch);
    }

    private async Task<string> FetchVersionAsync(CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, LauncherVersionUri);
            using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return UnknownVersion;

            await using var stream = await response.Content
                .ReadAsStreamAsync(ct)
                .ConfigureAwait(false);
            var payload = await JsonSerializer
                .DeserializeAsync<LauncherVersionPayload>(stream, JsonOptions, ct)
                .ConfigureAwait(false);
            return string.IsNullOrWhiteSpace(payload?.Version)
                ? UnknownVersion
                : payload.Version.Trim();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // A client timeout is not the caller cancelling: a degraded header is enough.
            return UnknownVersion;
        }
        catch (HttpRequestException)
        {
            return UnknownVersion;
        }
        catch (JsonException)
        {
            return UnknownVersion;
        }
        catch (IOException)
        {
            return UnknownVersion;
        }
    }

    private sealed record LauncherVersionPayload(
        [property: JsonPropertyName("version")] string? Version);
}

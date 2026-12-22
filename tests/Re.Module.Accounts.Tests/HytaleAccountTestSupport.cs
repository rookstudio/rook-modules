using System.Net;
using System.Text;
using System.Text.Json;
using Re.Accounts;
using Re.Accounts.Hytale;

namespace Re.Module.Accounts.Tests;

internal sealed record RecordedRequest(
    Uri Uri,
    string Method,
    IReadOnlyDictionary<string, string> Headers,
    string? Body,
    string? ContentType)
{
    public string? Header(string name) =>
        Headers.TryGetValue(name, out var value) ? value : null;

    public IReadOnlyDictionary<string, string> Form()
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(Body))
            return values;
        foreach (var pair in Body.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = pair.IndexOf('=', StringComparison.Ordinal);
            if (separator < 0)
                continue;
            values[Uri.UnescapeDataString(pair[..separator])] =
                Uri.UnescapeDataString(pair[(separator + 1)..].Replace('+', ' '));
        }

        return values;
    }
}

/// <summary>A deterministic HTTP transport that records the exact request shape before replying.</summary>
internal sealed class HytaleApiHandler : HttpMessageHandler
{
    private readonly List<(Func<HttpRequestMessage, bool> Match, Func<HttpResponseMessage> Response)>
        _routes = [];

    public List<RecordedRequest> Requests { get; } = [];

    public HytaleApiHandler Route(
        Func<HttpRequestMessage, bool> match,
        Func<HttpResponseMessage> response)
    {
        _routes.Add((match, response));
        return this;
    }

    public HytaleApiHandler Route(string uri, string json, HttpStatusCode status = HttpStatusCode.OK) =>
        Route(
            request => request.RequestUri == new Uri(uri, UriKind.Absolute),
            () => Json(status, json));

    public HytaleApiHandler Route(
        string uri,
        string method,
        string json,
        HttpStatusCode status = HttpStatusCode.OK) =>
        Route(
            request => request.Method.Method.Equals(method, StringComparison.OrdinalIgnoreCase)
                && request.RequestUri == new Uri(uri, UriKind.Absolute),
            () => Json(status, json));

    public HttpClient CreateClient() => new(this);

    public RecordedRequest Single(string method, string uriPrefix) =>
        Requests.Single(request =>
            request.Method.Equals(method, StringComparison.OrdinalIgnoreCase)
            && request.Uri.AbsoluteUri.StartsWith(uriPrefix, StringComparison.Ordinal));

    public static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var body = request.Content is null
            ? null
            : await request.Content.ReadAsStringAsync(cancellationToken);
        var headers = request.Headers.ToDictionary(
            header => header.Key,
            header => string.Join(",", header.Value),
            StringComparer.OrdinalIgnoreCase);
        if (request.Content?.Headers.ContentType is { } contentType)
            headers["Content-Type"] = contentType.MediaType ?? contentType.ToString();

        Requests.Add(new RecordedRequest(
            request.RequestUri!,
            request.Method.Method,
            headers,
            body,
            request.Content?.Headers.ContentType?.MediaType));

        foreach (var (match, response) in _routes)
        {
            if (match(request))
                return response();
        }

        return new HttpResponseMessage(HttpStatusCode.NotFound)
        {
            Content = new StringContent($"no route for {request.Method} {request.RequestUri}"),
        };
    }
}

/// <summary>Supplies an authorization code without opening a listener.</summary>
internal sealed class FakeAuthorizationReceiver(
    string code,
    Func<CancellationToken, Task<string>>? wait = null)
    : IHytaleAuthorizationReceiver
{
    public int Port { get; init; } = 43210;

    public string? ExpectedState { get; private set; }

    public bool Started { get; private set; }

    public Task StartAsync(CancellationToken ct = default)
    {
        Started = true;
        return Task.CompletedTask;
    }

    public Task<string> WaitForCodeAsync(string expectedState, CancellationToken ct = default)
    {
        ExpectedState = expectedState;
        return wait is null ? Task.FromResult(code) : wait(ct);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal static class AccountTestData
{
    public const string Uuid = "11111111-1111-4111-8111-111111111111";
    public const string OtherUuid = "22222222-2222-4222-8222-222222222222";
    public const string Version = "2026.01.02";

    public static Account Hytale(
        string uuid = Uuid,
        string name = "Steve",
        string id = "hytale:" + Uuid) => new()
    {
        Id = id,
        Provider = "hytale",
        Username = name,
        ProfileId = uuid,
        Profiles = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["hytale:uuid"] = uuid,
            ["hytale:name"] = name,
        },
    };

    public static string LauncherData(
        string uuid = Uuid,
        string name = "Steve",
        params (string Uuid, string Name)[] extra)
    {
        var profiles = new List<object> { new { uuid, username = name } };
        profiles.AddRange(extra.Select(profile => new { uuid = profile.Uuid, username = profile.Name }));
        return JsonSerializer.Serialize(new { owner = "owner-1", profiles });
    }
}

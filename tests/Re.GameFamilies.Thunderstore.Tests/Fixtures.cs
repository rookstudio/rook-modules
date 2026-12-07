using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using Re.GameFamilies.Thunderstore;

namespace Re.GameFamilies.Thunderstore.Tests;

internal sealed class FakeHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, int, HttpResponseMessage> _responder;

    public FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        : this((request, _) => responder(request))
    {
    }

    public FakeHandler(Func<HttpRequestMessage, int, HttpResponseMessage> responder) =>
        _responder = responder;

    public List<Uri> Requests { get; } = [];

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        Requests.Add(request.RequestUri!);
        return Task.FromResult(_responder(request, Requests.Count - 1));
    }
}

internal static class Fixtures
{
    public static ThunderstoreCommunity Community(
        long maxDownloadBytes = ThunderstoreCommunity.DefaultMaxDownloadBytes,
        long maxMetadataBytes = ThunderstoreCommunity.DefaultMaxMetadataBytes) =>
        new(
            "test",
            new Uri("https://thunderstore.io/"),
            "Rook-Test/1.0",
            new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "thunderstore.io",
                "ccdn.thunderstore.io",
            },
            maxDownloadBytes,
            maxMetadataBytes);

    public static HttpResponseMessage Json(
        string json,
        HttpStatusCode status = HttpStatusCode.OK) =>
        new(status)
        {
            Content = new ByteArrayContent(Encoding.UTF8.GetBytes(json))
            {
                Headers = { ContentType = new("application/json") },
            },
        };

    public static HttpResponseMessage Redirect(
        string location,
        HttpStatusCode status = HttpStatusCode.Redirect)
    {
        var response = new HttpResponseMessage(status);
        response.Headers.Location = new Uri(location);
        return response;
    }

    public static string VersionJson(
        string @namespace,
        string name,
        string version) =>
        JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["namespace"] = @namespace,
            ["name"] = name,
            ["version_number"] = version,
            ["description"] = "A package.",
            ["download_url"] = "https://thunderstore.io/pkg.zip",
            ["dependencies"] = Array.Empty<string>(),
        });

    public static byte[] Zip(params (string Path, byte[] Bytes)[] entries)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, bytes) in entries)
            {
                var entry = archive.CreateEntry(path);
                using var target = entry.Open();
                target.Write(bytes);
            }
        }
        return stream.ToArray();
    }

    public static byte[] Manifest(string @namespace, string name, string version) =>
        JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, string>
        {
            ["namespace"] = @namespace,
            ["name"] = name,
            ["version_number"] = version,
        });

    public static ThunderstorePackageVersion Version(
        string @namespace = "Owner",
        string name = "Pkg",
        string version = "1.0.0") =>
        new(
            @namespace,
            name,
            version,
            null,
            "https://thunderstore.io/pkg.zip",
            [],
            null);
}

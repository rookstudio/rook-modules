using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

namespace Re.GameFamilies.Thunderstore.Tests;

public sealed class ThunderstoreClientTests
{
    [Fact]
    public async Task AcceptsRedirectToAllowedCdnHost()
    {
        using var handler = new FakeHandler((_, index) => index == 0
            ? Fixtures.Redirect("https://ccdn.thunderstore.io/experimental/package/Owner/Pkg/1.0.0/")
            : Fixtures.Json(Fixtures.VersionJson("Owner", "Pkg", "1.0.0")));
        using var client = new ThunderstoreClient(Fixtures.Community(), handler);

        var version = await client.GetVersionAsync(
            "Owner", "Pkg", "1.0.0", CancellationToken.None);

        Assert.Equal("1.0.0", version.Version);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal("ccdn.thunderstore.io", handler.Requests[1].Host);
    }

    [Fact]
    public async Task RefusesRedirectToDisallowedHost()
    {
        using var handler = new FakeHandler(_ => Fixtures.Redirect("https://evil.example/pkg"));
        using var client = new ThunderstoreClient(Fixtures.Community(), handler);

        var exception = await Assert.ThrowsAsync<ThunderstoreVerificationException>(
            () => client.GetVersionAsync("Owner", "Pkg", "1.0.0", CancellationToken.None));

        Assert.Equal(ThunderstoreVerificationCodes.Redirect, exception.Code);
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData("http://thunderstore.io/pkg")]
    [InlineData("https://user:secret@thunderstore.io/pkg")]
    public async Task RefusesDowngradeOrCredentialRedirect(string location)
    {
        using var handler = new FakeHandler(_ => Fixtures.Redirect(location));
        using var client = new ThunderstoreClient(Fixtures.Community(), handler);

        var exception = await Assert.ThrowsAsync<ThunderstoreVerificationException>(
            () => client.GetVersionAsync("Owner", "Pkg", "1.0.0", CancellationToken.None));

        Assert.Equal(ThunderstoreVerificationCodes.Redirect, exception.Code);
    }

    [Fact]
    public async Task RefusesOversizedDeclaredDownload()
    {
        using var handler = new FakeHandler(_ =>
        {
            var content = new ByteArrayContent(new byte[] { 1, 2, 3 })
            {
                Headers = { ContentLength = 17 },
            };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        });
        using var client = new ThunderstoreClient(Fixtures.Community(maxDownloadBytes: 16), handler);

        var exception = await Assert.ThrowsAsync<ThunderstoreVerificationException>(
            () => client.DownloadAsync(Fixtures.Version(), CancellationToken.None));

        Assert.Equal(ThunderstoreVerificationCodes.Size, exception.Code);
    }

    [Fact]
    public async Task RefusesMetadataOverCap()
    {
        using var handler = new FakeHandler(
            _ => Fixtures.Json(Fixtures.VersionJson("Owner", "Pkg", "1.0.0")));
        using var client = new ThunderstoreClient(Fixtures.Community(maxMetadataBytes: 32), handler);

        var exception = await Assert.ThrowsAsync<ThunderstoreVerificationException>(
            () => client.GetVersionAsync("Owner", "Pkg", "1.0.0", CancellationToken.None));

        Assert.Equal(ThunderstoreVerificationCodes.Size, exception.Code);
    }

    [Fact]
    public async Task RefusesResponseIdentityMismatch()
    {
        using var handler = new FakeHandler(
            _ => Fixtures.Json(Fixtures.VersionJson("Owner", "Pkg", "1.0.1")));
        using var client = new ThunderstoreClient(Fixtures.Community(), handler);

        var exception = await Assert.ThrowsAsync<ThunderstoreVerificationException>(
            () => client.GetVersionAsync("Owner", "Pkg", "1.0.0", CancellationToken.None));

        Assert.Equal(ThunderstoreVerificationCodes.Identity, exception.Code);
    }

    [Fact]
    public async Task RefusesArchiveManifestIdentityMismatch()
    {
        var archive = Fixtures.Zip(
            ("manifest.json", Fixtures.Manifest("Owner", "Pkg", "2.0.0")),
            ("BepInEx/plugins/pkg.dll", new byte[] { 1, 2, 3 }));
        using var handler = new FakeHandler(
            _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(archive),
            });
        using var client = new ThunderstoreClient(Fixtures.Community(), handler);

        var exception = await Assert.ThrowsAsync<ThunderstoreVerificationException>(
            () => client.DownloadAsync(Fixtures.Version(), CancellationToken.None));

        Assert.Equal(ThunderstoreVerificationCodes.Identity, exception.Code);
    }

    [Fact]
    public async Task AcceptsAThunderstoreManifestWithoutNamespace()
    {
        var manifest = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, string>
        {
            ["name"] = "Pkg",
            ["version_number"] = "1.0.0",
        });
        var archive = Fixtures.Zip(
            ("manifest.json", manifest),
            ("BepInEx/plugins/pkg.dll", new byte[] { 1, 2, 3 }));
        using var handler = new FakeHandler(
            _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(archive),
            });
        using var client = new ThunderstoreClient(Fixtures.Community(), handler);

        var download = await client.DownloadAsync(Fixtures.Version(), CancellationToken.None);

        Assert.Equal(archive, download.Bytes);
    }

    [Fact]
    public async Task RefusesArchiveWithoutManifest()
    {
        var archive = Fixtures.Zip(("BepInEx/plugins/pkg.dll", new byte[] { 1, 2, 3 }));
        using var handler = new FakeHandler(
            _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(archive),
            });
        using var client = new ThunderstoreClient(Fixtures.Community(), handler);

        var exception = await Assert.ThrowsAsync<ThunderstoreVerificationException>(
            () => client.DownloadAsync(Fixtures.Version(), CancellationToken.None));

        Assert.Equal(ThunderstoreVerificationCodes.Manifest, exception.Code);
    }

    [Fact]
    public async Task ReturnsLowercaseSha256AndSizeForVerifiedArchive()
    {
        var archive = Fixtures.Zip(
            ("manifest.json", Fixtures.Manifest("Owner", "Pkg", "1.0.0")),
            ("BepInEx/plugins/pkg.dll", new byte[] { 1, 2, 3 }));
        var expected = Convert.ToHexStringLower(SHA256.HashData(archive));
        using var handler = new FakeHandler(
            _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(archive),
            });
        using var client = new ThunderstoreClient(Fixtures.Community(), handler);

        var download = await client.DownloadAsync(Fixtures.Version(), CancellationToken.None);

        Assert.Equal(expected, download.Sha256);
        Assert.Equal(archive.Length, download.Size);
        Assert.Equal(archive, download.Bytes);
        Assert.Equal("https://thunderstore.io/pkg.zip", download.SourceUrl);
    }

    [Fact]
    public async Task RefusesTooManyRedirects()
    {
        using var handler = new FakeHandler(
            (_, index) => Fixtures.Redirect($"https://thunderstore.io/hop/{index}"));
        using var client = new ThunderstoreClient(Fixtures.Community(), handler);

        var exception = await Assert.ThrowsAsync<ThunderstoreVerificationException>(
            () => client.GetVersionAsync("Owner", "Pkg", "1.0.0", CancellationToken.None));

        Assert.Equal(ThunderstoreVerificationCodes.Redirect, exception.Code);
        Assert.Equal(ThunderstoreClient.MaxRedirects + 1, handler.Requests.Count);
    }

    [Fact]
    public async Task RefusesInsecureDownloadUrlBeforeSending()
    {
        var version = Fixtures.Version() with { DownloadUrl = "http://thunderstore.io/pkg.zip" };
        using var handler = new FakeHandler(
            _ => throw new InvalidOperationException("The handler must not be reached."));
        using var client = new ThunderstoreClient(Fixtures.Community(), handler);

        var exception = await Assert.ThrowsAsync<ThunderstoreVerificationException>(
            () => client.DownloadAsync(version, CancellationToken.None));

        Assert.Equal(ThunderstoreVerificationCodes.Host, exception.Code);
        Assert.Empty(handler.Requests);
    }
}

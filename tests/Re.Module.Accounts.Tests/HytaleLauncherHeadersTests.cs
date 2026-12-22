using System.Net;
using FluentAssertions;
using Re.Accounts.Hytale;

namespace Re.Module.Accounts.Tests;

public sealed class HytaleLauncherHeadersTests
{
    [Fact]
    public async Task VersionIsCachedAndHeadersMatchTheReleaseLauncher()
    {
        var handler = new HytaleApiHandler().Route(
            request => request.RequestUri == HytaleLauncherHeaders.LauncherVersionUri,
            () => HytaleApiHandler.Json(HttpStatusCode.OK, """{"version":"2026.01.02"}"""));
        var headers = new HytaleLauncherHeaders(handler.CreateClient());

        var first = await headers.VersionAsync();
        var second = await headers.VersionAsync();

        first.Should().Be("2026.01.02");
        second.Should().Be(first);
        handler.Requests.Should().ContainSingle();
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://example.invalid/");
        await headers.ApplyAsync(request);
        request.Headers.GetValues("User-Agent").Should().ContainSingle()
            .Which.Should().Be("hytale-launcher/2026.01.02");
        request.Headers.GetValues("x-hytale-launcher-version").Should().ContainSingle()
            .Which.Should().Be("2026.01.02");
        request.Headers.GetValues("x-hytale-launcher-branch").Should().ContainSingle()
            .Which.Should().Be("release");
    }

    [Fact]
    public async Task VersionRefetchesAfterSixHours()
    {
        var calls = 0;
        var handler = new HytaleApiHandler().Route(
            request => request.RequestUri == HytaleLauncherHeaders.LauncherVersionUri,
            () =>
            {
                calls++;
                var version = calls == 1 ? "2026.01.02" : "2026.02.03";
                return HytaleApiHandler.Json(HttpStatusCode.OK, $$"""{"version":"{{version}}"}""");
            });
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var headers = new HytaleLauncherHeaders(handler.CreateClient(), clock);

        (await headers.VersionAsync()).Should().Be("2026.01.02");
        clock.Now = clock.Now.AddHours(5);
        (await headers.VersionAsync()).Should().Be("2026.01.02");
        calls.Should().Be(1);

        clock.Now = clock.Now.AddHours(2);
        (await headers.VersionAsync()).Should().Be("2026.02.03");
        calls.Should().Be(2);
    }

    [Fact]
    public async Task UnavailableVersionMetadataFallsBackToUnknown()
    {
        var handler = new HytaleApiHandler().Route(
            HytaleLauncherHeaders.LauncherVersionUri.AbsoluteUri,
            "{}",
            HttpStatusCode.InternalServerError);
        var headers = new HytaleLauncherHeaders(handler.CreateClient());

        (await headers.VersionAsync()).Should().Be(HytaleLauncherHeaders.UnknownVersion);

        using var request = new HttpRequestMessage(HttpMethod.Get, "https://example.invalid/");
        HytaleLauncherHeaders.Apply(request, HytaleLauncherHeaders.UnknownVersion);
        request.Headers.GetValues("User-Agent").Should().ContainSingle()
            .Which.Should().Be("hytale-launcher/unknown");
    }

    private sealed class ManualTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }
}

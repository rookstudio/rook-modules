using FluentAssertions;
using Re.Module.Netplay;
using Re.Module.Testing;

namespace Re.Module.Netplay.Tests;

/// <summary>The module is game-neutral and its foreground commands refuse without explicit
/// network/process consent.</summary>
public sealed class NetplayModuleTests
{
    [Fact]
    public async Task Module_RegistersThePartySurface()
    {
        await using var host = await ModuleTestHost.StartAsync(new NetplayModule());

        host.Commands.Select(command => command.Id.Value).Should().BeEquivalentTo(
            "re.product/party.host",
            "re.product/party.join",
            "re.product/party.status",
            "re.product/party.leave",
            "re.product/party.approve",
            "re.product/party.deny",
            "re.product/party.kick");
    }


    [Fact]
    public async Task Host_WithoutPortAndAdapter_RefusesClearly()
    {
        await using var host = await ModuleTestHost.StartAsync(new NetplayModule());

        var run = await host.RunAsync("party", "host", "--game", "unknown", "--yes");

        run.Succeeded.Should().BeFalse();
        run.StandardOutput.Should().Contain("No netplay adapter");
    }

    [Fact]
    public async Task Join_WithLaunchAndNoAdapter_RefusesBeforeStartingTheSidecar()
    {
        await using var host = await ModuleTestHost.StartAsync(new NetplayModule());
        var code = PartyCodec.Encode(new PartyInvite(
            Version: 1,
            SessionId: "0123456789abcdef",
            GameId: "unknown",
            Port: 25565,
            EndpointTicket: "endpoint" + new string('a', 128),
            Token: "token-token-token-token-token",
            ExpiresAt: DateTimeOffset.UtcNow.AddHours(1),
            Transport: "iroh"));

        var run = await host.RunAsync("party", "join", code, "--launch", "--yes");

        run.Succeeded.Should().BeFalse();
        run.StandardOutput.Should().Contain("No netplay adapter");
    }

    [Fact]
    public async Task Host_WithoutConsent_RefusesBeforeStartingTheSidecar()
    {
        await using var host = await ModuleTestHost.StartAsync(new NetplayModule());

        var run = await host.RunAsync("party", "host", "25565", "--game", "example-game");

        run.Succeeded.Should().BeFalse();
        run.StandardOutput.Should().Contain("--yes");
    }
}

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
            "re.product/party.join");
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

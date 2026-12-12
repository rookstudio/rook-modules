using FluentAssertions;
using Re.Module.Testing;

namespace Re.Module.Dev.Tests;

public sealed class DevModuleTests
{
    [Fact]
    public async Task LoadsTheDeveloperCommandsAndReportsTheHost()
    {
        await using var host = await ModuleTestHost.StartAsync(new DevModule());

        host.Commands.Select(command => command.Route).Should().BeEquivalentTo(
            "re.dev/dev.profile",
            "re.dev/dev.environment",
            "re.dev/dev.doctor");

        var profile = await host.RunAsync("dev", "profile");
        profile.Succeeded.Should().BeTrue(profile.StandardError);
        profile.StandardOutput.Should().Contain("Launcher");
        profile.StandardOutput.Should().Contain("Daemon socket");
    }

    [Fact]
    public async Task EnvironmentExposesThePortAndProfileContract()
    {
        await using var host = await ModuleTestHost.StartAsync(new DevModule());

        var environment = await host.RunAsync("dev", "environment");
        environment.Succeeded.Should().BeTrue(environment.StandardError);
        environment.StandardOutput.Should().Contain("ROOKD_PORT");
        environment.StandardOutput.Should().Contain("ROOK_RL_DAEMON_SOCKET");
    }

    [Fact]
    public async Task DoctorWarnsWhenTheTestHostUsesThePerUserProfile()
    {
        await using var host = await ModuleTestHost.StartAsync(new DevModule());

        var doctor = await host.RunAsync("dev", "doctor");
        doctor.Succeeded.Should().BeTrue(doctor.StandardError);
        doctor.StandardOutput.Should().Contain("warning");
        doctor.StandardOutput.Should().Contain("rl --profile");
    }
}

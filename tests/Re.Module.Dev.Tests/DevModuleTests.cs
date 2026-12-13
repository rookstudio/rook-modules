using FluentAssertions;
using Re.Module.Dev.Fixtures;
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
            "re.dev/dev.doctor",
            "re.dev/dev.inspect",
            "re.dev/dev.diff",
            "re.dev/dev.verify",
            "re.dev/dev.run",
            "re.dev/dev.scenario",
            "re.dev/dev.test",
            "re.dev/dev.audit",
            "re.dev/dev.gui",
            "re.dev/dev.fixture.list",
            "re.dev/dev.fixture.install",
            "re.dev/dev.fixture.remove",
            "re.dev/dev.registry.check",
            "re.dev/dev.registry.add",
            "re.dev/dev.registry.remove");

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
    public void ConformancePasses()
    {
        var paths = new Re.Platform.Local.ProductPaths(
            Path.Combine(Path.GetTempPath(), "dev-conformance", "data"),
            Path.Combine(Path.GetTempPath(), "dev-conformance", "config"),
            Path.Combine(Path.GetTempPath(), "dev-conformance", "cache"),
            Path.Combine(Path.GetTempPath(), "dev-conformance", "run"));
        var services = new Re.Module.Sdk.ModuleServices();
        services.Provide(paths);
        services.Provide<Re.Platform.IHostInfo>(new TestHostInfo(paths));
        services.Provide<Re.Platform.IPlatformEnvironment>(new TestPlatformEnvironment());

        var report = Re.Module.Sdk.ModuleConformance.Inspect(
            new DevModule(), services, Re.Module.Sdk.ModuleKind.Extension);

        report.IsValid.Should().BeTrue(
            string.Join("; ", report.Issues.Select(issue => issue.Message)));
    }

    [Fact]
    public async Task InspectReadsTheManifestWithoutLoadingTheModule()
    {
        var root = Path.Combine(Path.GetTempPath(), "dev-inspect-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(root);
        try
        {
            await File.WriteAllTextAsync(
                Path.Combine(root, "module.json"),
                """
                {
                  "schemaVersion": 3,
                  "kind": "extension",
                  "distribution": "registry",
                  "version": "1.2.3",
                  "id": "acme.inspect",
                  "assembly": "Acme.Inspect.dll",
                  "entry": "Acme.Inspect.Module",
                  "minHostApi": 3,
                  "capabilities": ["inspect:demo"],
                  "after": ["base"]
                }
                """);
            await using var host = await ModuleTestHost.StartAsync(new DevModule());

            var inspect = await host.RunAsync("dev", "inspect", root);

            inspect.Succeeded.Should().BeTrue(inspect.StandardError);
            inspect.StandardOutput.Should().Contain("acme.inspect");
            inspect.StandardOutput.Should().Contain("1.2.3");
            inspect.StandardOutput.Should().Contain("inspect:demo");
            inspect.StandardOutput.Should().Contain("source");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task DiffReportsManifestAndFileChanges()
    {
        var root = Path.Combine(Path.GetTempPath(), "dev-diff-" + Guid.NewGuid().ToString("n"));
        var left = Path.Combine(root, "left");
        var right = Path.Combine(root, "right");
        Directory.CreateDirectory(left);
        Directory.CreateDirectory(right);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(left, "module.json"), Manifest("1.0.0"));
            await File.WriteAllTextAsync(Path.Combine(right, "module.json"), Manifest("1.1.0"));
            await File.WriteAllTextAsync(Path.Combine(left, "old.txt"), "old");
            await File.WriteAllTextAsync(Path.Combine(right, "new.txt"), "new");
            await using var host = await ModuleTestHost.StartAsync(new DevModule());

            var diff = await host.RunAsync("dev", "diff", left, right);

            diff.Succeeded.Should().BeTrue(diff.StandardError);
            diff.StandardOutput.Should().Contain("1.0.0 -> 1.1.0");
            diff.StandardOutput.Should().Contain("new.txt");
            diff.StandardOutput.Should().Contain("old.txt");

            var strict = await host.RunAsync("dev", "diff", left, right, "--fail-on-change");
            strict.Succeeded.Should().BeFalse();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static string Manifest(string version) =>
        $$"""
        {
          "schemaVersion": 3,
          "kind": "extension",
          "distribution": "registry",
          "version": "{{version}}",
          "id": "acme.diff",
          "assembly": "Acme.Diff.dll",
          "entry": "Acme.Diff.Module",
          "minHostApi": 3
        }
        """;

    [Fact]
    public async Task RunRefusesThePerUserProfile()
    {
        await using var host = await ModuleTestHost.StartAsync(new DevModule());

        var run = await host.RunAsync("dev", "run", ".");

        run.Succeeded.Should().BeFalse();
        (run.StandardOutput + run.StandardError).Should().Contain("--profile");
    }

    [Fact]
    public async Task GuiRefusesThePerUserProfileBeforeStartingAnything()
    {
        await using var host = await ModuleTestHost.StartAsync(new DevModule());

        var gui = await host.RunAsync("dev", "gui", "--dry-run");

        gui.Succeeded.Should().BeFalse();
        (gui.StandardOutput + gui.StandardError).Should().Contain("--profile");
    }

    [Fact]
    public async Task FixtureAndRegistryCommandsRefuseWithoutAProfile()
    {
        await using var host = await ModuleTestHost.StartAsync(new DevModule());

        var fixture = await host.RunAsync("dev", "fixture", "install", "fake-game");
        fixture.Succeeded.Should().BeFalse();
        (fixture.StandardOutput + fixture.StandardError).Should().Contain("isolated profile");

        var list = await host.RunAsync("dev", "fixture", "list");
        list.Succeeded.Should().BeFalse();

        var registry = await host.RunAsync("dev", "registry", "check", ".");
        registry.Succeeded.Should().BeFalse();
        (registry.StandardOutput + registry.StandardError).Should().Contain("registry");
    }

    [Fact]
    public void TheFixtureModuleIsAValidGameContribution()
    {
        var report = Re.Module.Sdk.ModuleConformance.Inspect(
            new DevFixtureModule(), kind: Re.Module.Sdk.ModuleKind.Extension);

        report.IsValid.Should().BeTrue(
            string.Join("; ", report.Issues.Select(issue => issue.Message)));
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

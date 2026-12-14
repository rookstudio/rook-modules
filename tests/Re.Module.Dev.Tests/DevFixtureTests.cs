using FluentAssertions;
using Re.Module.Dev.Fixtures;
using Re.Product;

namespace Re.Module.Dev.Tests;

public sealed class DevFixtureTests
{
    [Theory]
    [InlineData("fake-game")]
    [InlineData("game")]
    [InlineData("fixture")]
    [InlineData("FAKE-GAME")]
    public void KnownFixtureNamesNormalize(string name)
    {
        DevFixtures.TryNormalize(name, out var normalized).Should().BeTrue();
        normalized.Should().Be(DevFixtures.FakeGame);
    }

    [Fact]
    public void UnknownFixtureNamesAreRejected()
    {
        DevFixtures.TryNormalize("not-a-fixture", out _).Should().BeFalse();
    }

    [Fact]
    public void TheInstalledFixtureCopiesIntoADevelopmentRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "dev-fixture-test", Guid.NewGuid().ToString("n"));
        var data = Path.Combine(root, "data");
        var source = DevFixtures.ModuleRoot(data);
        var modules = Path.Combine(root, "modules");
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(modules);
        File.WriteAllText(Path.Combine(source, "module.json"), """{"id":"dev.fixture","version":"1.0.0"}""");
        try
        {
            DevFixtures.CopyInstalled(data, modules, "acme.game").Should().BeTrue();
            File.Exists(Path.Combine(modules, DevFixtures.ModuleId, "module.json"))
                .Should().BeTrue();
            DevFixtures.CopyInstalled(data, modules, DevFixtures.ModuleId).Should().BeFalse();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task TheFakeGameIsReadyAndDoesNotClaimAFileTarget()
    {
        var status = await new DevFixtureGame().InspectAsync();

        status.Id.Should().Be("fixture:fake-game");
        status.Ready.Should().BeTrue();
        status.InstallState.Should().Be(LauncherGameInstallState.Installed);
        status.Targets.Should().BeEmpty();
        status.Instances.Should().BeEmpty();
    }

    [Fact]
    public async Task TheFakeGameAlsoProvidesVersionUpdateAndVerifySurfaces()
    {
        var game = new DevFixtureGame();

        var versions = await game.ListAsync(null);
        var update = await game.CheckAsync("fixture");
        var verify = await game.VerifyAsync("fixture");
        var repair = await game.RepairAsync(new GameRepairRequest(InstanceId: "fixture"));

        versions.Should().HaveCount(2);
        versions[0].Version.Should().Be("1.0.0");
        versions[0].Installed.Should().BeTrue();
        update.Available.Should().BeFalse();
        update.Mandatory.Should().BeFalse();
        verify.Complete.Should().BeTrue();
        verify.ChecksKind.Should().Be("presence");
        repair.Complete.Should().BeTrue();
    }

    [Fact]
    public async Task TheFakeGameAlsoProvidesAReadOnlyContentSurface()
    {
        var game = new DevFixtureGame();

        game.ConflictKindMap.Should().NotBeNull();
        var packages = await game.SearchAsync(new ContentQuery());
        var resolution = await game.ResolveAsync(new ContentPlanRequest("fixture", []));

        packages.Should().ContainSingle().Which.Id.Should().Be("fixture:package");
        resolution.CanApply.Should().BeTrue();
        resolution.Packages.Should().ContainSingle();
    }
}

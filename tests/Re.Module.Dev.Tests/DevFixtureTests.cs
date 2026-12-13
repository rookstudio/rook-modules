using FluentAssertions;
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
    public async Task TheFakeGameIsReadyAndDoesNotClaimAFileTarget()
    {
        var status = await new DevFixtureGame().InspectAsync();

        status.Id.Should().Be("fixture:fake-game");
        status.Ready.Should().BeTrue();
        status.InstallState.Should().Be(LauncherGameInstallState.Installed);
        status.Targets.Should().BeEmpty();
        status.Instances.Should().BeEmpty();
    }
}

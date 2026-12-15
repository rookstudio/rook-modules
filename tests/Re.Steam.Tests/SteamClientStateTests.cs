using FluentAssertions;

namespace Re.Steam.Tests;

public sealed class SteamClientStateTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "re-steam-client-tests", Guid.NewGuid().ToString("n"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
                TestDirectory.Delete(_root);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void APidFilePointingAtASteamProcessMeansRunning()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, "steam.pid"), "4242");

        var state = SteamClientProbe.Inspect(_root, _ => "steam");

        state.Running.Should().BeTrue();
        state.Pid.Should().Be(4242);
        state.Detail.Should().Contain("4242");
    }

    [Fact]
    public void APidFilePointingAtAnotherProcessIsStale()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, "steam.pid"), "4242");

        var state = SteamClientProbe.Inspect(_root, _ => "bash");

        state.Running.Should().BeFalse();
        state.Pid.Should().Be(4242);
        state.Detail.Should().Contain("stale");
    }

    [Fact]
    public void AMalformedPidFileIsNotRunning()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, "steam.pid"), "not-a-pid");

        SteamClientProbe.Inspect(
            _root, _ => "steam", home: Path.Combine(_root, "empty-home")).Running
            .Should().BeFalse();
    }

    [Fact]
    public void NoPidFileIsNotRunning()
    {
        Directory.CreateDirectory(_root);

        SteamClientProbe.Inspect(
            _root, _ => "steam", home: Path.Combine(_root, "empty-home")).Running
            .Should().BeFalse();
    }
}

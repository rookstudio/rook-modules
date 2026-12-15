using System.Runtime.InteropServices;
using FluentAssertions;

namespace Re.Steam.Tests;

/// <summary>The real process boundary against a fake executable: arguments, stdout/stderr and the
/// exit code are observed without starting the user's Steam client.</summary>
public sealed class ProcessSteamCommandRunnerTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "re-steam-process-tests", Guid.NewGuid().ToString("n"));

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
    public async Task ForwardsArgumentsAndCapturesTheFrontProcessExit()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return;

        var script = Path.Combine(_root, "fake-steam.sh");
        Directory.CreateDirectory(_root);
        await File.WriteAllTextAsync(script, """
            #!/bin/sh
            printf 'arg:%s\n' "$@"
            printf 'front-end-error' >&2
            exit 7
            """);
        File.SetUnixFileMode(
            script,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var result = await new ProcessSteamCommandRunner().RunAsync(
            new SteamCommandSpec(script, ["-applaunch", "105600"]), default);

        result.Started.Should().BeTrue();
        result.ExitCode.Should().Be(7);
        result.Output.Should().Contain("arg:-applaunch").And.Contain("arg:105600");
        result.Error.Should().Contain("front-end-error");
    }

    [Fact]
    public async Task AHandoffReturnsAfterStartingTheClient()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return;

        var script = Path.Combine(_root, "fake-steam.sh");
        Directory.CreateDirectory(_root);
        await File.WriteAllTextAsync(script, """
            #!/bin/sh
            sleep 2
            """);
        File.SetUnixFileMode(
            script,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var started = System.Diagnostics.Stopwatch.StartNew();

        var result = await new ProcessSteamCommandRunner().RunAsync(
            new SteamCommandSpec(script, ["-applaunch", "105600"]) { WaitForExit = false },
            default);

        result.Started.Should().BeTrue();
        result.AwaitingSteam.Should().BeTrue();
        started.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task AMissingExecutableIsAResultNotAnException()
    {
        var result = await new ProcessSteamCommandRunner().RunAsync(
            new SteamCommandSpec(Path.Combine(_root, "missing-steam"), []), default);

        result.Started.Should().BeFalse();
        result.Error.Should().NotBeEmpty();
    }
}

using FluentAssertions;
using Re.Module.Sdk;
using Re.Module.Testing;
using Re.Platform;
using Re.Platform.Local;

namespace Re.Module.Dev.Tests;

public sealed class DevWorkflowTests
{
    [Fact]
    public async Task WatchOnceRunsTheLauncherAndExitsWithItsStatus()
    {
        if (OperatingSystem.IsWindows())
            return;

        var root = TempRoot("dev-watch-once-");
        try
        {
            var project = Directory.CreateDirectory(Path.Combine(root, "project")).FullName;
            var counter = Path.Combine(root, "count.txt");
            var launcher = WriteLauncher(root, counter, producesPackage: false);

            await using var host = await StartAsync(root, launcher);

            var run = await host.RunAsync("dev", "watch", project, "--once");

            run.Succeeded.Should().BeTrue(run.StandardOutput + run.StandardError);
            File.ReadAllLines(counter).Should().HaveCount(1);
            run.StandardOutput.Should().Contain("Runs");
            run.StandardOutput.Should().Contain("new");
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task WatchRerunsWhenTheSourceFingerprintChanges()
    {
        if (OperatingSystem.IsWindows())
            return;

        var root = TempRoot("dev-watch-change-");
        try
        {
            var project = Directory.CreateDirectory(Path.Combine(root, "project")).FullName;
            var counter = Path.Combine(root, "count.txt");
            var launcher = WriteLauncher(root, counter, producesPackage: false);

            await using var host = await StartAsync(root, launcher);

            var watch = host.RunAsync(
                "dev", "watch", project, "--interval", "1", "--max-runs", "2");
            await WaitForLinesAsync(counter, 1, TimeSpan.FromSeconds(15));
            await File.WriteAllTextAsync(Path.Combine(project, "edit.txt"), "changed");

            var run = await watch.WaitAsync(TimeSpan.FromSeconds(30));

            run.Succeeded.Should().BeTrue(run.StandardOutput + run.StandardError);
            File.ReadAllLines(counter).Should().HaveCount(2);
            run.StandardOutput.Should().Contain("change");
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task WatchRejectsAnOutOfRangeInterval()
    {
        if (OperatingSystem.IsWindows())
            return;

        var root = TempRoot("dev-watch-interval-");
        try
        {
            var project = Directory.CreateDirectory(Path.Combine(root, "project")).FullName;
            var counter = Path.Combine(root, "count.txt");
            var launcher = WriteLauncher(root, counter, producesPackage: false);

            await using var host = await StartAsync(root, launcher);

            var run = await host.RunAsync("dev", "watch", project, "--interval", "0");

            run.Succeeded.Should().BeFalse();
            (run.StandardOutput + run.StandardError).Should().Contain("interval");
            File.Exists(counter).Should().BeFalse();
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task BenchMeasuresCheckAndPackOnce()
    {
        if (OperatingSystem.IsWindows())
            return;

        var root = TempRoot("dev-bench-");
        try
        {
            var project = Directory.CreateDirectory(Path.Combine(root, "project")).FullName;
            var counter = Path.Combine(root, "count.txt");
            var launcher = WriteLauncher(root, counter, producesPackage: true);

            await using var host = await StartAsync(root, launcher);

            var run = await host.RunAsync("dev", "bench", project, "--runs", "1");

            run.Succeeded.Should().BeTrue(run.StandardOutput + run.StandardError);
            run.StandardOutput.Should().Contain("Check");
            run.StandardOutput.Should().Contain("Pack");
            run.StandardOutput.Should().Contain("bytes");
            File.ReadAllLines(counter).Should().HaveCount(2);
        }
        finally
        {
            TryDelete(root);
        }
    }

    private static Task<ModuleTestHost> StartAsync(string root, string launcher)
    {
        var profile = Directory.CreateDirectory(Path.Combine(root, "profile")).FullName;
        var services = new ModuleServices();
        var paths = ProductPaths.FromProfileRoot(profile);
        services.Provide(paths);
        services.Provide<IHostInfo>(new TestHostInfo(paths) { Executable = launcher });
        return ModuleTestHost.StartAsync(
            new DevModule(),
            new ModuleTestHostOptions { Services = services });
    }

    private static string WriteLauncher(string root, string counter, bool producesPackage)
    {
        var path = Path.Combine(root, "fake-rl.sh");
        var lines = new List<string>
        {
            "#!/usr/bin/env bash",
            "set -e",
            $"printf 'run\\n' >> '{counter}'",
        };
        if (producesPackage)
        {
            lines.Add("out=");
            lines.Add("prev=");
            lines.Add("for arg in \"$@\"; do");
            lines.Add("  if [ \"$prev\" = \"--output\" ]; then out=\"$arg\"; fi");
            lines.Add("  prev=\"$arg\"");
            lines.Add("done");
            lines.Add("if [ -n \"$out\" ]; then");
            lines.Add("  mkdir -p \"$out\"");
            lines.Add("  printf 'package' > \"$out/acme-1.0.0.tar.gz\"");
            lines.Add("fi");
        }
        lines.Add("exit 0");
        File.WriteAllLines(path, lines);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
                | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }
        return path;
    }

    private static async Task WaitForLinesAsync(string path, int count, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (File.Exists(path) && File.ReadAllLines(path).Length >= count)
                return;
            await Task.Delay(50);
        }
        throw new Xunit.Sdk.XunitException(
            $"'{path}' did not reach {count} line(s) within {timeout.TotalSeconds:0}s.");
    }

    private static string TempRoot(string prefix)
    {
        var root = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static void TryDelete(string root)
    {
        try
        {
            Directory.Delete(root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

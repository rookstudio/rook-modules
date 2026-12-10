
using System.Diagnostics;

namespace Re.GameFamilies.Loaders.Tests;

public sealed class WineDllOverridesTests : IDisposable
{
    private readonly string _prefix = Path.Combine(
        Path.GetTempPath(), "re-wine-overrides", Guid.NewGuid().ToString("n"));

    public WineDllOverridesTests() => Directory.CreateDirectory(_prefix);

    private static string? FindWine()
    {
        var configured = Environment.GetEnvironmentVariable("RL_WINE");
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured))
            return configured;
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
                     .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(directory, "wine");
            if (File.Exists(candidate))
                return candidate;
        }
        return null;
    }

    private static (int ExitCode, string Output, string Error) RunWine(
        string wine,
        string prefix,
        params string[] arguments)
    {
        var start = new ProcessStartInfo(wine)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.Environment["WINEPREFIX"] = prefix;
        start.Environment["WINEDEBUG"] = "-all";
        start.Environment["DISPLAY"] = string.Empty;
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        if (!process.WaitForExit(120_000))
        {
            process.Kill(entireProcessTree: true);
            return (-1, output, error + " wine timed out");
        }
        return (process.ExitCode, output, error);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_prefix))
                Directory.Delete(_prefix, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void EnsureAddsTheOverrideAndRemoveRestoresTheOriginalRegistry()
    {
        var registry = Path.Combine(_prefix, "user.reg");
        File.WriteAllText(registry, """
            WINE REGISTRY Version 2
            [Software\\Wine\\DllOverrides] 123
            #time=1dd099d5457dd96
            "api-ms-win-crt-heap-l1-1-0"="native,builtin"
            """);

        var result = WineDllOverrides.Ensure(_prefix, "winhttp", "native,builtin");

        Assert.True(result.Succeeded);
        Assert.True(result.Changed);
        Assert.Contains("\"winhttp\"=\"native,builtin\"", File.ReadAllText(registry));
        Assert.Single(Directory.GetFiles(_prefix, "user.reg.rook-backup-*"));
        Assert.True(File.Exists(Path.Combine(_prefix, "rook-wine-overrides.json")));

        var removed = WineDllOverrides.Remove(_prefix, "winhttp");

        Assert.True(removed.Succeeded);
        Assert.True(removed.Changed);
        Assert.DoesNotContain("winhttp", File.ReadAllText(registry));
        Assert.False(File.Exists(Path.Combine(_prefix, "rook-wine-overrides.json")));
    }

    [Fact]
    public void EnsureUsesATimeStampedSectionInsteadOfAppendingADuplicate()
    {
        var registry = Path.Combine(_prefix, "user.reg");
        File.WriteAllText(registry, """
            WINE REGISTRY Version 2
            [Software\Wine\DllOverrides] 123
            #time=1dd099d5457dd96
            "api-ms-win-crt-heap-l1-1-0"="native,builtin"
            """);

        WineDllOverrides.Ensure(_prefix, "winhttp", "native,builtin");

        var text = File.ReadAllText(registry);
        var sections = text.Split("[Software\\\\Wine\\\\DllOverrides]").Length - 1;
        Assert.Equal(1, sections);
        Assert.Contains("#time=1dd099d5457dd96", text);
    }

    [Fact]
    public void EnsureCreatesTheSectionAndIsIdempotent()
    {
        var registry = Path.Combine(_prefix, "user.reg");
        File.WriteAllText(registry, "WINE REGISTRY Version 2\n");

        var first = WineDllOverrides.Ensure(_prefix, "winhttp", "native,builtin");
        var second = WineDllOverrides.Ensure(_prefix, "winhttp", "native,builtin");

        Assert.True(first.Changed);
        Assert.True(second.Succeeded);
        Assert.False(second.Changed);
        var text = File.ReadAllText(registry);
        Assert.Contains("[Software\\\\Wine\\\\DllOverrides]", text);
        Assert.Contains("\"winhttp\"=\"native,builtin\"", text);
    }

    [Fact]
    public void RealWinePrefixRoundTripsTheOverride()
    {
        if (!OperatingSystem.IsLinux())
            return;
        var wine = FindWine();
        if (wine is null)
            return;

        var prefix = Path.Combine(_prefix, "pfx");
        Directory.CreateDirectory(prefix);
        var added = RunWine(wine, prefix, "reg", "add",
            @"HKCU\Software\Wine\DllOverrides", "/v", "winhttp", "/d", "builtin", "/f");
        Assert.True(added.ExitCode == 0, added.Output + added.Error);

        var ensure = WineDllOverrides.Ensure(prefix, "winhttp", "native,builtin");

        Assert.True(ensure.Succeeded, ensure.Detail);
        Assert.True(ensure.Changed);
        var set = RunWine(wine, prefix, "reg", "query",
            @"HKCU\Software\Wine\DllOverrides", "/v", "winhttp");
        Assert.True(set.ExitCode == 0, set.Output + set.Error);
        Assert.Contains("native,builtin", set.Output + set.Error);

        var removed = WineDllOverrides.Remove(prefix, "winhttp");

        Assert.True(removed.Succeeded, removed.Detail);
        var restored = RunWine(wine, prefix, "reg", "query",
            @"HKCU\Software\Wine\DllOverrides", "/v", "winhttp");
        Assert.True(restored.ExitCode == 0, restored.Output + restored.Error);
        Assert.Contains("builtin", restored.Output + restored.Error);
        Assert.DoesNotContain("native,builtin", restored.Output + restored.Error);
    }

    [Fact]
    public void RemoveLeavesAValueItDoesNotOwn()
    {
        var registry = Path.Combine(_prefix, "user.reg");
        File.WriteAllText(registry, """
            WINE REGISTRY Version 2
            [Software\\Wine\\DllOverrides] 123
            "winhttp"="builtin"
            """);

        var result = WineDllOverrides.Remove(_prefix, "winhttp");

        Assert.False(result.Changed);
        Assert.Contains("\"winhttp\"=\"builtin\"", File.ReadAllText(registry));
    }
}

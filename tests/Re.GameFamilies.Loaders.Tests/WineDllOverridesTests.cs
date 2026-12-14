using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;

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

    private static string? RequireWine()
    {
        if (!OperatingSystem.IsLinux())
            return null;
        var wine = FindWine();
        if (wine is not null)
            return wine;
        var required = string.Equals(
            Environment.GetEnvironmentVariable("RL_REQUIRE_WINE"),
            "1",
            StringComparison.Ordinal);
        Assert.False(required, "RL_REQUIRE_WINE=1 requires Wine on PATH or RL_WINE.");
        return null;
    }

    private static string? FindWineserver(string wine)
    {
        var directory = Path.GetDirectoryName(wine);
        if (!string.IsNullOrEmpty(directory))
        {
            var sibling = Path.Combine(directory, "wineserver");
            if (File.Exists(sibling))
                return sibling;
        }
        foreach (var path in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
                     .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(path, "wineserver");
            if (File.Exists(candidate))
                return candidate;
        }
        return null;
    }

    private static void FlushWine(string wine, string prefix)
    {
        if (FindWineserver(wine) is not { } server)
            return;
        var start = new ProcessStartInfo(server)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.Environment["WINEPREFIX"] = prefix;
        start.ArgumentList.Add("-k");
        using var process = Process.Start(start)!;
        process.WaitForExit(30_000);
    }

    private static string HashRegistry(string prefix) =>
        Convert.ToHexStringLower(
            SHA256.HashData(File.ReadAllBytes(Path.Combine(prefix, "user.reg"))));

    private static void RecordEvidence(
        string wine,
        string prefix,
        string path,
        string beforeQuery,
        string afterEnsureQuery,
        string afterRemoveQuery,
        bool receiptPresent,
        IReadOnlyList<string> backupsAfterEnsure,
        IReadOnlyList<string> backupsAfterRemove,
        string hashBefore,
        string hashAfterEnsure,
        string hashAfterRemove)
    {
        var version = RunWine(wine, prefix, "--version");
        var receipt = Path.Combine(prefix, "rook-wine-overrides.json");
        var evidence = new
        {
            Wine = (version.Output + version.Error).Trim(),
            WineExitCode = version.ExitCode,
            BeforeQuery = beforeQuery,
            AfterEnsureQuery = afterEnsureQuery,
            AfterRemoveQuery = afterRemoveQuery,
            ReceiptPath = receipt,
            ReceiptPresentAfterEnsure = receiptPresent,
            BackupsAfterEnsure = backupsAfterEnsure,
            BackupsAfterRemove = backupsAfterRemove,
            UserRegistrySha256Before = hashBefore,
            UserRegistrySha256AfterEnsure = hashAfterEnsure,
            UserRegistrySha256AfterRemove = hashAfterRemove,
        };
        var target = Directory.Exists(path)
            ? Path.Combine(path, "wine-dll-overrides-evidence.json")
            : path;
        var directory = Path.GetDirectoryName(target);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);
        File.WriteAllText(
            target,
            JsonSerializer.Serialize(evidence, new JsonSerializerOptions { WriteIndented = true }));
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
    public void EnsureRefusesAMissingRegistryWithoutBackupOrReceipt()
    {
        var result = WineDllOverrides.Ensure(_prefix, "winhttp", "native,builtin");

        Assert.False(result.Succeeded);
        Assert.False(result.Changed);
        Assert.Empty(Directory.GetFiles(_prefix));

        var removed = WineDllOverrides.Remove(_prefix, "winhttp");

        Assert.True(removed.Succeeded);
        Assert.False(removed.Changed);
        Assert.Empty(Directory.GetFiles(_prefix));
    }

    [Fact]
    public void EnsureDoesNotReadAnOverrideFromAnEarlierSection()
    {
        var registry = Path.Combine(_prefix, "user.reg");
        File.WriteAllText(registry, """
            WINE REGISTRY Version 2
            [Software\\Wine\\AppDefaults\\game.exe\\DllOverrides] 123
            "winhttp"="old"

            [Software\\Wine\\DllOverrides] 123
            "winhttp"="native,builtin"
            """);

        var result = WineDllOverrides.Ensure(_prefix, "winhttp", "native,builtin");

        Assert.True(result.Succeeded);
        Assert.False(result.Changed);
        var lines = File.ReadAllLines(registry);
        var appDefault = Array.IndexOf(
            lines, "[Software\\\\Wine\\\\AppDefaults\\\\game.exe\\\\DllOverrides] 123");
        var main = Array.IndexOf(lines, "[Software\\\\Wine\\\\DllOverrides] 123");
        Assert.True(appDefault >= 0 && main >= 0);
        Assert.Equal("\"winhttp\"=\"old\"", lines[appDefault + 1]);
        Assert.Equal("\"winhttp\"=\"native,builtin\"", lines[main + 1]);
        Assert.Empty(Directory.GetFiles(_prefix, "user.reg.rook-backup-*"));
    }

    [Fact]
    public void EnsureStopsAtTheNextSectionAndIgnoresAnotherSectionsOverride()
    {
        var registry = Path.Combine(_prefix, "user.reg");
        File.WriteAllText(registry, """
            WINE REGISTRY Version 2
            [Software\\Wine\\DllOverrides] 123
            #time=1dd099d5457dd96

            [Software\\Wine\\AppDefaults\\game.exe\\DllOverrides] 123
            "winhttp"="native,builtin"
            """);

        var result = WineDllOverrides.Ensure(_prefix, "winhttp", "native,builtin");

        Assert.True(result.Succeeded);
        Assert.True(result.Changed);
        var lines = File.ReadAllLines(registry);
        var main = Array.IndexOf(lines, "[Software\\\\Wine\\\\DllOverrides] 123");
        var appDefault = Array.IndexOf(
            lines, "[Software\\\\Wine\\\\AppDefaults\\\\game.exe\\\\DllOverrides] 123");
        Assert.True(main >= 0 && appDefault >= 0);
        Assert.Equal("\"winhttp\"=\"native,builtin\"", lines[main + 1]);
        Assert.Equal("\"winhttp\"=\"native,builtin\"", lines[appDefault + 1]);
    }

    [Fact]
    public void EnsureAndRemoveTouchOnlyTheMainSection()
    {
        var registry = Path.Combine(_prefix, "user.reg");
        File.WriteAllText(registry, """
            WINE REGISTRY Version 2
            [Software\\Wine\\AppDefaults\\game.exe\\DllOverrides] 123
            "winhttp"="old"

            [Software\\Wine\\DllOverrides] 123
            "winhttp"="builtin"
            """);

        var ensured = WineDllOverrides.Ensure(_prefix, "winhttp", "native,builtin");

        Assert.True(ensured.Succeeded);
        Assert.True(ensured.Changed);
        var lines = File.ReadAllLines(registry);
        var appDefault = Array.IndexOf(
            lines, "[Software\\\\Wine\\\\AppDefaults\\\\game.exe\\\\DllOverrides] 123");
        var main = Array.IndexOf(lines, "[Software\\\\Wine\\\\DllOverrides] 123");
        Assert.True(appDefault >= 0 && main >= 0);
        Assert.Equal("\"winhttp\"=\"old\"", lines[appDefault + 1]);
        Assert.Equal("\"winhttp\"=\"native,builtin\"", lines[main + 1]);

        var removed = WineDllOverrides.Remove(_prefix, "winhttp");

        Assert.True(removed.Succeeded);
        Assert.True(removed.Changed);
        lines = File.ReadAllLines(registry);
        appDefault = Array.IndexOf(
            lines, "[Software\\\\Wine\\\\AppDefaults\\\\game.exe\\\\DllOverrides] 123");
        main = Array.IndexOf(lines, "[Software\\\\Wine\\\\DllOverrides] 123");
        Assert.Equal("\"winhttp\"=\"old\"", lines[appDefault + 1]);
        Assert.Equal("\"winhttp\"=\"builtin\"", lines[main + 1]);
    }

    [Fact]
    public void RealWinePrefixRoundTripsTheOverride()
    {
        var wine = RequireWine();
        if (wine is null)
            return;

        var prefix = Path.Combine(_prefix, "pfx");
        Directory.CreateDirectory(prefix);
        var added = RunWine(wine, prefix, "reg", "add",
            @"HKCU\Software\Wine\DllOverrides", "/v", "winhttp", "/d", "builtin", "/f");
        Assert.True(added.ExitCode == 0, added.Output + added.Error);
        FlushWine(wine, prefix);

        var before = RunWine(wine, prefix, "reg", "query",
            @"HKCU\Software\Wine\DllOverrides", "/v", "winhttp");
        Assert.True(before.ExitCode == 0, before.Output + before.Error);
        FlushWine(wine, prefix);
        var hashBefore = HashRegistry(prefix);

        var ensure = WineDllOverrides.Ensure(prefix, "winhttp", "native,builtin");

        Assert.True(ensure.Succeeded, ensure.Detail);
        Assert.True(ensure.Changed);
        var set = RunWine(wine, prefix, "reg", "query",
            @"HKCU\Software\Wine\DllOverrides", "/v", "winhttp");
        Assert.True(set.ExitCode == 0, set.Output + set.Error);
        Assert.Contains("native,builtin", set.Output + set.Error);
        FlushWine(wine, prefix);
        var hashAfterEnsure = HashRegistry(prefix);
        var receiptPath = Path.Combine(prefix, "rook-wine-overrides.json");
        var receiptPresent = File.Exists(receiptPath);
        var backupsAfterEnsure = Directory.GetFiles(prefix, "user.reg.rook-backup-*")
            .Order(StringComparer.Ordinal)
            .ToArray();

        var removed = WineDllOverrides.Remove(prefix, "winhttp");

        Assert.True(removed.Succeeded, removed.Detail);
        var restored = RunWine(wine, prefix, "reg", "query",
            @"HKCU\Software\Wine\DllOverrides", "/v", "winhttp");
        Assert.True(restored.ExitCode == 0, restored.Output + restored.Error);
        Assert.Contains("builtin", restored.Output + restored.Error);
        Assert.DoesNotContain("native,builtin", restored.Output + restored.Error);
        FlushWine(wine, prefix);
        var hashAfterRemove = HashRegistry(prefix);
        var backupsAfterRemove = Directory.GetFiles(prefix, "user.reg.rook-backup-*")
            .Order(StringComparer.Ordinal)
            .ToArray();

        if (Environment.GetEnvironmentVariable("RL_WINE_EVIDENCE") is { Length: > 0 } evidence)
        {
            RecordEvidence(
                wine,
                prefix,
                evidence,
                (before.Output + before.Error).Trim(),
                (set.Output + set.Error).Trim(),
                (restored.Output + restored.Error).Trim(),
                receiptPresent,
                backupsAfterEnsure,
                backupsAfterRemove,
                hashBefore,
                hashAfterEnsure,
                hashAfterRemove);
        }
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

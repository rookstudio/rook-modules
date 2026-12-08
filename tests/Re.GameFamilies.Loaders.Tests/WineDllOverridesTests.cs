
namespace Re.GameFamilies.Loaders.Tests;

public sealed class WineDllOverridesTests : IDisposable
{
    private readonly string _prefix = Path.Combine(
        Path.GetTempPath(), "re-wine-overrides", Guid.NewGuid().ToString("n"));

    public WineDllOverridesTests() => Directory.CreateDirectory(_prefix);

    public void Dispose()
    {
        if (Directory.Exists(_prefix))
            Directory.Delete(_prefix, recursive: true);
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

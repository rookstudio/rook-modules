using Re.GameFamilies.Loaders;
using Re.Module.Recipes;
using Re.Product;

namespace Re.Module.Recipes.Tests;

public sealed class RecipeWineRuntimeTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "re-recipe-wine", Guid.NewGuid().ToString("n"));

    public RecipeWineRuntimeTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public void EnsureWineRuntimeTargetsTheProtonCompatdataPrefix()
    {
        if (!OperatingSystem.IsLinux())
            return;
        using var http = new HttpClient();
        var runtime = RecipeTestRuntime.Create(_root, http);
        var pack = RecipeTestRuntime.Pack(runtime);
        Assert.Equal("steam-handoff", pack.Launch.Default);
        Assert.True(pack.Loader.TopLevelFiles.Contains(
            "winhttp.dll", StringComparer.OrdinalIgnoreCase));

        var library = Path.Combine(_root, "library");
        var appId = pack.Game.Stores[0].AppId;
        var prefix = Path.Combine(
            library,
            "steamapps",
            "compatdata",
            appId.Value,
            "pfx");
        Directory.CreateDirectory(prefix);
        var registry = Path.Combine(prefix, "user.reg");
        File.WriteAllText(registry, """
            WINE REGISTRY Version 2
            [Software\\Wine\\AppDefaults\\game.exe\\DllOverrides] 123
            "winhttp"="disabled"

            [Software\\Wine\\DllOverrides] 123
            #time=1dd099d5457dd96
            """);
        var app = new StoreApp(
            RecipeTestProviders.SteamKind,
            appId.Value,
            pack.DisplayName,
            Installed: true,
            InstallDirectory: Path.Combine(library, "steamapps", "common", pack.Id),
            LibraryRoot: library)
        {
            InstallState = "installed",
        };
        var status = new RecipePackStatus(
            pack,
            true,
            library,
            app,
            new LoaderState(
                false, "No local loader installation.", null, 0, false, false, false),
            null,
            0,
            0,
            false,
            Path.Combine(_root, "data"),
            app.InstallDirectory,
            "next");

        var ensured = runtime.EnsureWineRuntime(pack, status);

        Assert.NotNull(ensured);
        Assert.True(ensured!.Succeeded, ensured.Detail);
        Assert.True(ensured.Changed);
        var lines = File.ReadAllLines(registry);
        var main = Array.IndexOf(lines, "[Software\\\\Wine\\\\DllOverrides] 123");
        var appDefault = Array.IndexOf(
            lines, "[Software\\\\Wine\\\\AppDefaults\\\\game.exe\\\\DllOverrides] 123");
        Assert.True(main >= 0 && appDefault >= 0);
        Assert.Equal("\"winhttp\"=\"native,builtin\"", lines[main + 1]);
        Assert.Equal("\"winhttp\"=\"disabled\"", lines[appDefault + 1]);
        Assert.True(File.Exists(Path.Combine(prefix, "rook-wine-overrides.json")));

        var removed = runtime.RemoveWineRuntime(pack, status);

        Assert.NotNull(removed);
        Assert.True(removed!.Succeeded, removed.Detail);
        Assert.True(removed.Changed);
        lines = File.ReadAllLines(registry);
        main = Array.IndexOf(lines, "[Software\\\\Wine\\\\DllOverrides] 123");
        appDefault = Array.IndexOf(
            lines, "[Software\\\\Wine\\\\AppDefaults\\\\game.exe\\\\DllOverrides] 123");
        Assert.Equal("#time=1dd099d5457dd96", lines[main + 1]);
        Assert.Equal("\"winhttp\"=\"disabled\"", lines[appDefault + 1]);
        Assert.False(File.Exists(Path.Combine(prefix, "rook-wine-overrides.json")));
    }
}

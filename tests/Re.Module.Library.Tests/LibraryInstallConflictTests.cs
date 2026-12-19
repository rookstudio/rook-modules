using System.Text.Json;
using FluentAssertions;
using Re.Abi;
using Re.Module.Library.Import;
using Re.Module.Library.Install;
using Re.Module.Library.Local;
using Re.Module.Library.Metadata;
using Re.Module.Proton.Compatibility;
using Re.Module.Sdk;
using Re.Module.Testing;
using Re.Product;
using Re.Testing;

namespace Re.Module.Library.Tests;

public sealed class LibraryInstallConflictTests
{
    [Fact]
    public async Task InstallRefusesARecipeGameIdOwnedByAUserEntryWithoutWritingFiles()
    {
        var root = Path.Combine(
            Path.GetTempPath(), "re-library-installer-tests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(root);
        var install = Path.Combine(root, "install");
        var recipePath = Path.Combine(root, "recipe.json");
        await File.WriteAllTextAsync(recipePath, JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            id = "installer-conflict",
            name = "Installer Conflict",
            game = new
            {
                id = "demo",
                name = "Installed Demo",
                executable = "bin/game.sh",
            },
            stages = new object[]
            {
                new
                {
                    name = "write",
                    steps = new object[]
                    {
                        new { type = "write_file", path = "data.txt", content = "data\n" },
                    },
                },
            },
        }));
        var settings = Settings(root);
        await using var host = await StartAsync(Services(new InMemoryStore()), settings);

        var add = await host.RunAsync(
            "--json", "library", "add", "demo", "--name", "User Demo",
            "--executable", "/bin/true");
        add.Succeeded.Should().BeTrue(add.StandardOutput + add.StandardError);

        var plan = await host.RunAsync(
            "--json", "library", "install", "plan", recipePath,
            "--install-dir", install);
        plan.Succeeded.Should().BeTrue(plan.StandardOutput + plan.StandardError);
        Directory.Exists(install).Should().BeFalse();

        var run = await host.RunAsync(
            "--json", "library", "install", "run", recipePath,
            "--install-dir", install, "--yes");

        run.Succeeded.Should().BeFalse();
        (run.StandardOutput + run.StandardError).Should()
            .Contain(InstallerErrors.GameConflict);
        Directory.Exists(install).Should().BeFalse();
        File.Exists(Path.Combine(install, ".rook", "install.json")).Should().BeFalse();
        Directory.Exists(Path.Combine(root, "installer-cache", "installer-conflict")).Should()
            .BeFalse();
        (await host.RunAsync("library", "install", "status", "installer-conflict")).Succeeded
            .Should().BeFalse();

        var game = await host.ModuleStore.GetAsync<LocalGame>(
            new EntityRef(LibraryRecipeStore.Kind, "demo"));
        game.Should().NotBeNull();
        game!.Name.Should().Be("User Demo");
        game.Metadata?.Source.Should().Be("rook");
        game.Metadata?.SourceId.Should().BeNull();
        game.DefaultProfile!.Executable.Should().Be("/bin/true");
    }

    [Fact]
    public async Task RepairRefusesWhenAUserEntryTookTheRecipeGameIdAfterAFailure()
    {
        var root = Path.Combine(
            Path.GetTempPath(), "re-library-installer-tests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(root);
        var install = Path.Combine(root, "install");
        var recipePath = Path.Combine(root, "recipe.json");
        await File.WriteAllTextAsync(recipePath, JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            id = "installer-repair-conflict",
            name = "Installer Repair Conflict",
            game = new
            {
                id = "demo",
                name = "Installed Demo",
                executable = "bin/game.sh",
            },
            stages = new object[]
            {
                new
                {
                    name = "run",
                    steps = new object[]
                    {
                        new { type = "write_file", path = "partial.txt", content = "partial\n" },
                        new { type = "execute", program = "bin/missing.sh" },
                    },
                },
            },
        }));
        var settings = Settings(root);
        await using var host = await StartAsync(Services(new InMemoryStore()), settings);

        var run = await host.RunAsync(
            "library", "install", "run", recipePath, "--install-dir", install, "--yes");
        run.Succeeded.Should().BeFalse();
        File.Exists(Path.Combine(install, "partial.txt")).Should().BeTrue();
        var add = await host.RunAsync(
            "--json", "library", "add", "demo", "--name", "User Demo",
            "--executable", "/bin/true");
        add.Succeeded.Should().BeTrue(add.StandardOutput + add.StandardError);

        var repair = await host.RunAsync(
            "--json", "library", "install", "repair", "installer-repair-conflict", "--yes");

        repair.Succeeded.Should().BeFalse();
        (repair.StandardOutput + repair.StandardError).Should()
            .Contain(InstallerErrors.GameConflict);
        File.ReadAllText(Path.Combine(install, "partial.txt")).Should().Be("partial\n");
        using var journal = JsonDocument.Parse(
            await File.ReadAllTextAsync(Path.Combine(install, ".rook", "install.json")));
        journal.RootElement.GetProperty("status").GetString().Should().Be("failed");

        var game = await host.ModuleStore.GetAsync<LocalGame>(
            new EntityRef(LibraryRecipeStore.Kind, "demo"));
        game.Should().NotBeNull();
        game!.Metadata?.Source.Should().Be("rook");
        game.DefaultProfile!.Executable.Should().Be("/bin/true");
    }

    [Fact]
    public async Task InstallBindsAGameEntryTheRecipeAlreadyOwns()
    {
        var root = Path.Combine(
            Path.GetTempPath(), "re-library-installer-tests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(root);
        var install = Path.Combine(root, "install");
        var recipePath = Path.Combine(root, "recipe.json");
        await File.WriteAllTextAsync(recipePath, JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            id = "installer-owned",
            name = "Installer Owned",
            game = new
            {
                id = "demo",
                name = "Installed Demo",
                executable = "bin/game.sh",
            },
            stages = new object[]
            {
                new
                {
                    name = "write",
                    steps = new object[]
                    {
                        new { type = "write_file", path = "data.txt", content = "data\n" },
                    },
                },
            },
        }));
        var settings = Settings(root);
        await using var host = await StartAsync(Services(new InMemoryStore()), settings);
        await host.ModuleStore.SetAsync(
            new EntityRef(LibraryRecipeStore.Kind, "demo"),
            new LocalGame(
                "demo",
                "Owned Demo",
                Metadata: new LocalGameMetadata(Source: "installer", SourceId: "installer-owned"),
                Profiles:
                [
                    new LocalLaunchProfile("default", "Default", "/bin/true", IsDefault: true),
                ]));

        var run = await host.RunAsync(
            "--json", "library", "install", "run", recipePath,
            "--install-dir", install, "--yes");

        run.Succeeded.Should().BeTrue(run.StandardOutput + run.StandardError);
        (run.StandardOutput + run.StandardError).Should()
            .NotContain(InstallerErrors.GameConflict);
        File.ReadAllText(Path.Combine(install, "data.txt")).Should().Be("data\n");

        var game = await host.ModuleStore.GetAsync<LocalGame>(
            new EntityRef(LibraryRecipeStore.Kind, "demo"));
        game.Should().NotBeNull();
        game!.Name.Should().Be("Owned Demo");
        game.Metadata?.Source.Should().Be("installer");
        game.Metadata?.SourceId.Should().Be("installer-owned");
        game.DefaultProfile!.Executable.Should().Be("/bin/true");
    }

    private static ModuleServices Services(IStore store)
    {
        var services = new ModuleServices();
        services.Provide<IStore>(store);
        return services;
    }

    private static Dictionary<string, string> Settings(string root) =>
        new(StringComparer.Ordinal)
        {
            ["RL_COMPONENTS_ROOT"] = Path.Combine(root, "components"),
            ["RL_COMPONENTS_CACHE"] = Path.Combine(root, "cache"),
            ["RL_COMPONENTS_CATALOG"] = "",
            ["RL_RUNNERS_ROOT"] = Path.Combine(root, "runners"),
            ["RL_RUNNERS_CACHE"] = Path.Combine(root, "runner-cache"),
            ["RL_RUNNERS_CATALOG"] = "",
            ["RL_STEAM_ROOT"] = "",
            ["RELIB_STEAM_ROOT"] = "",
            ["RL_STEAM_HOME"] = root,
            ["RL_LUTRIS_DATA"] = "",
            ["RL_LUTRIS_CONFIG"] = "",
            ["RL_LIBRARY_ROOT"] = Path.Combine(root, "library"),
            ["RL_INSTALLER_CACHE"] = Path.Combine(root, "installer-cache"),
        };

    private static Task<ModuleTestHost> StartAsync(
        ModuleServices services,
        IReadOnlyDictionary<string, string> configuration) =>
        ModuleTestHost.StartAsync(
            new CombinedLibraryModule(
                new LibraryModule(),
                new LocalLibraryModule(),
                new ProtonCompatibilityModule(),
                new ImportLibraryModule(),
                new InstallLibraryModule(),
                new MetadataLibraryModule()),
            new ModuleTestHostOptions
            {
                Services = services,
                Configuration = configuration,
                Settings = configuration.Keys.ToArray(),
            });

    private sealed class CombinedLibraryModule(params ILauncherModule[] modules)
        : ILauncherModule
    {
        public string Id => "library.tests";

        public IReadOnlyList<ModuleCommandGroup> Groups =>
            modules.SelectMany(module => module.Groups).ToArray();

        public void Configure(IModuleConfiguration builder)
        {
            foreach (var module in modules)
                module.Configure(builder);
        }
    }
}

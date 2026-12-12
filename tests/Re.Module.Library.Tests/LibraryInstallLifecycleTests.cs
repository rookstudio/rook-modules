using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using FluentAssertions;
using Re.Abi;
using Re.Module.Proton.Compatibility;
using Re.Module.Library.Import;
using Re.Module.Library.Install;
using Re.Module.Library.Local;
using Re.Module.Library.Metadata;
using Re.Module.Sdk;
using Re.Module.Testing;
using Re.Platform.Local;
using Re.Testing;

namespace Re.Module.Library.Tests;

public sealed class LibraryInstallLifecycleTests
{
    [Fact]
    public async Task InstallRecordsOwnershipVerifiesTamperingAndPreservesExternalSiblings()
    {
        if (OperatingSystem.IsWindows())
            return;
        var root = Path.Combine(
            Path.GetTempPath(), "re-library-installer-tests", Guid.NewGuid().ToString("n"));
        var source = Path.Combine(root, "source");
        Directory.CreateDirectory(Path.Combine(source, "bin"));
        var script = Path.Combine(source, "bin", "game.sh");
        await File.WriteAllTextAsync(script, "#!/bin/sh\nexit 0\n");
        var archive = Path.Combine(root, "payload.zip");
        ZipFile.CreateFromDirectory(source, archive);
        var hash = Convert.ToHexStringLower(
            SHA256.HashData(await File.ReadAllBytesAsync(archive)));
        var install = Path.Combine(root, "install");
        var recipePath = Path.Combine(root, "recipe.json");
        await File.WriteAllTextAsync(recipePath, JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            id = "installer-lifecycle",
            name = "Installer Lifecycle",
            stages = new object[]
            {
                new
                {
                    name = "payload",
                    steps = new object[]
                    {
                        new
                        {
                            type = "download",
                            url = new Uri(archive).AbsoluteUri,
                            hash,
                            hashAlgorithm = "sha256",
                            to = "payload.zip",
                            bytes = new FileInfo(archive).Length,
                        },
                        new { type = "extract", archive = "payload.zip", to = "." },
                        new { type = "chmodx", path = "bin/game.sh" },
                    },
                },
                new
                {
                    name = "configure",
                    steps = new object[]
                    {
                        new { type = "write_file", path = "config.ini", content = "key=value\n" },
                        new
                        {
                            type = "execute",
                            program = "bin/game.sh",
                            workDir = ".",
                        },
                    },
                },
            },
        }));
        var settings = Settings(root);
        var storePath = Path.Combine(root, "product.db");
        await using (var first = await StartAsync(
            Services(new SqliteAppStore(storePath)), settings))
        {
            var run = await first.RunAsync(
                "--json", "library", "install", "run", recipePath,
                "--install-dir", install, "--yes");
            run.Succeeded.Should().BeTrue(run.StandardOutput + run.StandardError);
        }

        var manifestPath = Path.Combine(install, ".rook", "ownership.json");
        File.Exists(manifestPath).Should().BeTrue();
        using (var manifest = JsonDocument.Parse(await File.ReadAllTextAsync(manifestPath)))
        {
            var entries = manifest.RootElement.GetProperty("entries").EnumerateArray()
                .Select(entry => entry.GetProperty("path").GetString())
                .ToArray();
            entries.Should().Contain("bin/game.sh");
            entries.Should().Contain("bin");
            entries.Should().Contain("config.ini");
            entries.Should().Contain(".rook/install.json");
            entries.Should().Contain(".rook/ownership.json");
        }

        var external = Path.Combine(install, "external.txt");
        await File.WriteAllTextAsync(external, "user data");
        var outside = Path.Combine(root, "outside.txt");
        await File.WriteAllTextAsync(outside, "outside");
        await using var host = await StartAsync(
            Services(new SqliteAppStore(storePath)), settings);

        var verified = await host.RunAsync(
            "--json", "library", "install", "verify", "installer-lifecycle");
        verified.Succeeded.Should().BeTrue(verified.StandardOutput + verified.StandardError);
        var verification = Payload(verified.StandardOutput);
        verification.GetProperty("clean").GetBoolean().Should().BeTrue();
        verification.GetProperty("unowned").GetInt32().Should().Be(1);
        verification.GetProperty("unverifiable").GetArrayLength().Should().Be(1);

        await File.AppendAllTextAsync(Path.Combine(install, "config.ini"), "tampered\n");
        var tampered = await host.RunAsync(
            "--json", "library", "install", "verify", "installer-lifecycle");
        tampered.Succeeded.Should().BeFalse();
        var tamperedPayload = Payload(tampered.StandardOutput);
        tamperedPayload.GetProperty("clean").GetBoolean().Should().BeFalse();
        tamperedPayload.GetProperty("modified").GetInt32().Should().BeGreaterThan(0);
        tamperedPayload.GetProperty("issues").EnumerateArray()
            .Should().Contain(issue =>
                issue.GetProperty("path").GetString() == "config.ini"
                && issue.GetProperty("kind").GetString() == "modified");

        var preview = await host.RunAsync(
            "--json", "library", "install", "uninstall", "installer-lifecycle");
        preview.Succeeded.Should().BeTrue(preview.StandardOutput + preview.StandardError);
        var previewPayload = Payload(preview.StandardOutput);
        previewPayload.GetProperty("preview").GetBoolean().Should().BeTrue();
        previewPayload.GetProperty("status").GetString().Should().Be("planned");
        var previewRemoved = previewPayload.GetProperty("removed").EnumerateArray()
            .Select(path => path.GetString()).ToArray();
        previewRemoved.Should().Contain("config.ini");
        previewRemoved.Should().NotContain("external.txt");

        var uninstall = await host.RunAsync(
            "--json", "library", "install", "uninstall", "installer-lifecycle", "--yes");
        uninstall.Succeeded.Should().BeTrue(uninstall.StandardOutput + uninstall.StandardError);
        var uninstallPayload = Payload(uninstall.StandardOutput);
        uninstallPayload.GetProperty("status").GetString().Should().Be("removed");
        var removed = uninstallPayload.GetProperty("removed").EnumerateArray()
            .Select(path => path.GetString()).ToArray();
        removed.Should().Contain("config.ini");
        removed.Should().Contain("bin/game.sh");
        removed.Should().NotContain("external.txt");
        uninstallPayload.GetProperty("kept").EnumerateArray()
            .Select(path => path.GetString()).Should().Contain("external.txt");
        File.Exists(Path.Combine(install, "config.ini")).Should().BeFalse();
        File.Exists(Path.Combine(install, "bin", "game.sh")).Should().BeFalse();
        File.Exists(external).Should().BeTrue();

        var status = await host.RunAsync(
            "library", "install", "status", "installer-lifecycle");
        status.Succeeded.Should().BeFalse();
        (status.StandardOutput + status.StandardError).Should()
            .Contain(InstallerErrors.NotInstalled);
    }

    [Fact]
    public async Task InstallUninstallRefusesSymlinkEscapesAndVerifyReportsThem()
    {
        if (!OperatingSystem.IsLinux())
            return;
        var root = Path.Combine(
            Path.GetTempPath(), "re-library-installer-tests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(root);
        var install = Path.Combine(root, "install");
        var outside = Path.Combine(root, "outside.txt");
        await File.WriteAllTextAsync(outside, "outside");
        var recipePath = Path.Combine(root, "recipe.json");
        await File.WriteAllTextAsync(recipePath, JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            id = "installer-symlink-lifecycle",
            name = "Installer Symlink Lifecycle",
            stages = new object[]
            {
                new
                {
                    name = "write",
                    steps = new object[]
                    {
                        new { type = "write_file", path = "data.txt", content = "data\n" },
                        new { type = "write_file", path = "keep.txt", content = "keep\n" },
                    },
                },
            },
        }));
        var settings = Settings(root);
        await using var host = await StartAsync(Services(new InMemoryStore()), settings);

        var run = await host.RunAsync(
            "library", "install", "run", recipePath, "--install-dir", install, "--yes");
        run.Succeeded.Should().BeTrue(run.StandardOutput + run.StandardError);
        File.Delete(Path.Combine(install, "data.txt"));
        File.CreateSymbolicLink(Path.Combine(install, "data.txt"), outside);

        var verify = await host.RunAsync(
            "--json", "library", "install", "verify", "installer-symlink-lifecycle");
        verify.Succeeded.Should().BeFalse();
        Payload(verify.StandardOutput).GetProperty("issues").EnumerateArray()
            .Should().Contain(issue =>
                issue.GetProperty("path").GetString() == "data.txt"
                && issue.GetProperty("kind").GetString() == "unsafe");

        var uninstall = await host.RunAsync(
            "library", "install", "uninstall", "installer-symlink-lifecycle", "--yes");

        uninstall.Succeeded.Should().BeFalse();
        (uninstall.StandardOutput + uninstall.StandardError).Should()
            .Contain(InstallerErrors.PathEscape);
        File.Exists(outside).Should().BeTrue();
        File.Exists(Path.Combine(install, "keep.txt")).Should().BeTrue();
    }

    [Fact]
    public async Task InstallUninstallCleansUpAFailedInstall()
    {
        if (OperatingSystem.IsWindows())
            return;
        var root = Path.Combine(
            Path.GetTempPath(), "re-library-installer-tests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(root);
        var install = Path.Combine(root, "install");
        var recipePath = Path.Combine(root, "recipe.json");
        await File.WriteAllTextAsync(recipePath, JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            id = "installer-not-succeeded",
            name = "Installer Not Succeeded",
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

        var uninstall = await host.RunAsync(
            "--json", "library", "install", "uninstall", "installer-not-succeeded", "--yes");

        uninstall.Succeeded.Should().BeTrue(
            uninstall.StandardOutput + uninstall.StandardError);
        Payload(uninstall.StandardOutput).GetProperty("status").GetString().Should()
            .Be("removed");
        File.Exists(Path.Combine(install, "partial.txt")).Should().BeFalse();
        var status = await host.RunAsync(
            "library", "install", "status", "installer-not-succeeded");
        status.Succeeded.Should().BeFalse();
        (status.StandardOutput + status.StandardError).Should()
            .Contain(InstallerErrors.NotInstalled);
    }

    [Fact]
    public void InstallLeaseRejectsAConcurrentOperationOnTheSameRoot()
    {
        var root = Path.Combine(
            Path.GetTempPath(), "re-library-installer-tests", Guid.NewGuid().ToString("n"));
        using var first = LibraryInstallLease.Acquire(root);

        var second = () => LibraryInstallLease.Acquire(root);

        second.Should().Throw<InstallerException>()
            .Which.Code.Should().Be(InstallerErrors.Busy);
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

    private static JsonElement Payload(string output)
    {
        using var document = JsonDocument.Parse(output.Trim());
        return document.RootElement.GetProperty("data").GetProperty("payload").Clone();
    }

    private sealed class CombinedLibraryModule(params ILauncherModule[] modules)
        : ILauncherModule
    {
        public string Id => "library.tests";

        public IReadOnlyList<ModuleCommandGroup> Groups =>
            modules.SelectMany(module => module.Groups).ToArray();

        public void Register(IModuleBuilder builder)
        {
            foreach (var module in modules)
                module.Register(builder);
        }
    }
}

using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Re.Module.Proton.Compatibility;
using Re.Module.Sdk;
using Re.Product;

namespace Re.Module.Proton.Tests;

public sealed class DownloadedArchiveCleanupTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "re-proton-archive-cleanup-tests", Guid.NewGuid().ToString("n"));

    public DownloadedArchiveCleanupTests() => Directory.CreateDirectory(_root);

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
    public async Task ProtonInstallerDeletesArchiveAfterSuccessAndKeepsItOnFailure()
    {
        var toolsRoot = Path.Combine(_root, "tools");
        var cache = Path.Combine(_root, "cache");
        var archive = Path.Combine(_root, "GE-Proton9-1.tar.gz");
        WriteTarGz(
            archive,
            ("GE-Proton9-1/proton", "#!/bin/sh\nexit 0\n"),
            ("GE-Proton9-1/version", "GE-Proton9-1\n"));
        var hash = Sha512(archive);
        var size = new FileInfo(archive).Length;
        var entry = new ProtonCatalogEntry(
            Id: "ge-proton-9-1",
            DisplayName: "GE-Proton 9-1",
            Folder: "GE-Proton9-1",
            Channel: "stable",
            Version: "GE-Proton9-1",
            Url: new Uri(archive).AbsoluteUri,
            Sha512: hash,
            Bytes: size,
            Provider: "ge-test");
        var installer = new ProtonInstaller(Options(cache), () => toolsRoot);

        var tool = await installer.InstallAsync(entry, replace: false, CancellationToken.None);

        tool.Bytes.Should().Be(size);
        File.Exists(Path.Combine(tool.Path, "proton")).Should().BeTrue();
        ArchivesIn(cache).Should().BeEmpty();
        File.Exists(archive).Should().BeTrue();

        var broken = Path.Combine(_root, "GE-Broken.tar.gz");
        WriteTarGz(broken, ("GE-Broken/readme.txt", "no compatibility tool"));
        var brokenEntry = entry with
        {
            Id = "ge-broken",
            Folder = "GE-Broken",
            Url = new Uri(broken).AbsoluteUri,
            Sha512 = Sha512(broken),
            Bytes = new FileInfo(broken).Length,
        };
        Func<Task> failed = () => installer.InstallAsync(
            brokenEntry, replace: false, CancellationToken.None);

        await failed.Should().ThrowAsync<InvalidOperationException>();
        ArchivesIn(cache).Should().ContainSingle();
        Directory.Exists(Path.Combine(toolsRoot, "GE-Broken")).Should().BeFalse();
    }

    [Fact]
    public async Task ManagedRunnerInstallerDeletesArchiveAfterSuccessAndKeepsItOnFailure()
    {
        var runners = Path.Combine(_root, "runners");
        var cache = Path.Combine(_root, "runner-cache");
        var archive = Path.Combine(_root, "wine-test.tar.gz");
        WriteTarGz(archive, ("wine-test/bin/wine", "#!/bin/sh\nexit 0\n"));
        var size = new FileInfo(archive).Length;

        var runner = await ManagedRunnerInstaller.InstallAsync(
            id: "wine-test",
            kind: "wine",
            version: "1.0",
            url: new Uri(archive).AbsoluteUri,
            checksum: Sha256(archive),
            checksumAlgorithm: "sha256",
            runnersRoot: runners,
            cacheRoot: cache,
            replace: false,
            ct: CancellationToken.None);

        runner.Bytes.Should().Be(size);
        Directory.Exists(runner.Root).Should().BeTrue();
        File.Exists(runner.Executable).Should().BeTrue();
        ArchivesIn(cache).Should().BeEmpty();
        File.Exists(archive).Should().BeTrue();

        var broken = Path.Combine(_root, "broken-runner.tar.gz");
        WriteTarGz(broken, ("broken/readme.txt", "no wine binary"));
        Func<Task> failed = () => ManagedRunnerInstaller.InstallAsync(
            id: "broken-runner",
            kind: "wine",
            version: "1.0",
            url: new Uri(broken).AbsoluteUri,
            checksum: Sha256(broken),
            checksumAlgorithm: "sha256",
            runnersRoot: runners,
            cacheRoot: cache,
            replace: false,
            ct: CancellationToken.None);

        var refusal = await failed.Should().ThrowAsync<ManagedRunnerException>();
        refusal.Which.Code.Should().Be(ManagedRunnerErrors.ExecutableMissing);
        ArchivesIn(cache).Should().ContainSingle();
        Directory.Exists(Path.Combine(runners, "broken-runner")).Should().BeFalse();
    }

    [Fact]
    public async Task ManagedComponentInstallerDeletesArchiveAfterSuccessAndKeepsItOnFailure()
    {
        var components = Path.Combine(_root, "components");
        var cache = Path.Combine(_root, "component-cache");
        var archive = Path.Combine(_root, "dxvk-1.0.zip");
        WriteDxvkZip(archive, "dxvk-1.0", includeX86: true);
        var size = new FileInfo(archive).Length;

        var component = await ManagedComponentInstaller.InstallAsync(
            id: "dxvk-test",
            kind: ComponentKinds.Dxvk,
            version: "1.0",
            url: new Uri(archive).AbsoluteUri,
            checksum: Sha256(archive),
            checksumAlgorithm: "sha256",
            componentsRoot: components,
            cacheRoot: cache,
            replace: false,
            ct: CancellationToken.None);

        component.Bytes.Should().Be(size);
        component.Files.Should().HaveCount(8);
        Directory.Exists(component.Root).Should().BeTrue();
        File.Exists(Path.Combine(component.Root, "x64", "d3d9.dll")).Should().BeTrue();
        ArchivesIn(cache).Should().BeEmpty();
        File.Exists(archive).Should().BeTrue();

        var broken = Path.Combine(_root, "dxvk-broken.zip");
        WriteDxvkZip(broken, "dxvk-broken", includeX86: false);
        Func<Task> failed = () => ManagedComponentInstaller.InstallAsync(
            id: "dxvk-broken",
            kind: ComponentKinds.Dxvk,
            version: "1.0",
            url: new Uri(broken).AbsoluteUri,
            checksum: Sha256(broken),
            checksumAlgorithm: "sha256",
            componentsRoot: components,
            cacheRoot: cache,
            replace: false,
            ct: CancellationToken.None);

        var refusal = await failed.Should().ThrowAsync<ComponentException>();
        refusal.Which.Code.Should().Be(ComponentErrors.FilesMissing);
        ArchivesIn(cache).Should().ContainSingle();
        Directory.Exists(Path.Combine(components, "dxvk-broken")).Should().BeFalse();
    }

    [Fact]
    public async Task CatalogRefreshDeletesDownloadedArchiveButKeepsLocalCatalogFile()
    {
        var cache = Path.Combine(_root, "catalog-cache");
        var source = Path.Combine(_root, "runtime-catalog.json");
        var hash = WriteCatalog(source);
        var options = Options(cache);

        var downloaded = await new ProtonCatalog(options).RefreshAsync(
            new Uri(source).AbsoluteUri, hash, localFile: false, CancellationToken.None);

        downloaded.Entries.Should().Be(1);
        File.Exists(Path.Combine(cache, "catalog.json")).Should().BeTrue();
        ArchivesIn(cache).Should().BeEmpty();
        File.Exists(source).Should().BeTrue();

        var local = await new ProtonCatalog(options).RefreshAsync(
            source, hash, localFile: true, CancellationToken.None);

        local.Entries.Should().Be(1);
        File.Exists(Path.Combine(cache, "catalog.json")).Should().BeTrue();
        ArchivesIn(cache).Should().BeEmpty();
        File.Exists(source).Should().BeTrue();
    }

    private static ModuleOptions Options(string cache) =>
        new ModuleOptions(
            false,
            null,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["RL_PROTON_CACHE"] = cache,
            }).WithSettings(
            ["RL_PROTON_CACHE", "RL_PROTON_CATALOG", "RL_PROTON_CATALOG_CACHE"]);

    private static string[] ArchivesIn(string directory) =>
        Directory.Exists(directory)
            ? Directory.GetFiles(directory, "*.archive", SearchOption.AllDirectories)
            : [];

    private static void WriteTarGz(string path, params (string Name, string Content)[] entries)
    {
        using var file = File.Create(path);
        using var gzip = new GZipStream(file, CompressionLevel.Fastest);
        using var tar = new TarWriter(gzip, TarEntryFormat.Pax);
        foreach (var (name, content) in entries)
        {
            var bytes = Encoding.UTF8.GetBytes(content);
            tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name)
            {
                DataStream = new MemoryStream(bytes),
            });
        }
    }

    private static void WriteDxvkZip(string path, string folder, bool includeX86)
    {
        using var file = File.Create(path);
        using var zip = new ZipArchive(file, ZipArchiveMode.Create);
        var architectures = includeX86 ? new[] { "x64", "x86" } : new[] { "x64" };
        var names = new[] { "d3d9.dll", "d3d10core.dll", "d3d11.dll", "dxgi.dll" };
        foreach (var arch in architectures)
        {
            foreach (var name in names)
            {
                var entry = zip.CreateEntry($"{folder}/{arch}/{name}");
                using var stream = entry.Open();
                stream.Write(Encoding.UTF8.GetBytes($"{folder}/{arch}/{name}"));
            }
        }
    }

    private static string WriteCatalog(string path)
    {
        File.WriteAllText(
            path,
            JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                entries = new[]
                {
                    new
                    {
                        id = "ge-runtime",
                        displayName = "GE Runtime",
                        folder = "GE-Runtime",
                        channel = "stable",
                        version = "GE-Runtime",
                        url = "file:///unused",
                        sha512 = new string('c', 128),
                        bytes = 1L,
                        provider = "ge-test",
                        architecture = ProtonArchitectures.X86_64,
                    },
                },
            }));
        return Convert.ToHexString(SHA512.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
    }

    private static string Sha256(string path) =>
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();

    private static string Sha512(string path) =>
        Convert.ToHexString(SHA512.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
}

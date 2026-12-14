using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Re.GameFamilies.Loaders;
using Re.GameFamilies.Thunderstore;
using Re.GameKit;
using Re.Product;

namespace Re.Module.Recipes.Tests;

/// <summary>Verification hashes the loader manifest and every active-profile file. Repair restores
/// the loader and only the affected non-config package files, at the exact recorded versions.</summary>
public sealed class RecipeVerifyTests
{
    private const string ModPath = "BepInEx/plugins/Author-Mod/Mod.dll";
    private const string ExtraPath = "BepInEx/plugins/Author-Mod/Extra.dll";
    private const string ConfigPath = "BepInEx/config/Author-Mod.cfg";

    [Fact]
    public async Task VerifyCountsProfileFilesAndFindsATamperedFile()
    {
        using var temp = new RecipeCapabilitiesTests.TempRoot();
        var runtime = RecipeCapabilitiesTests.Runtime(temp.Path, allowEffects: true);
        var pack = runtime.Find("repo")!;
        var profile = SeedProfile(
            runtime,
            pack,
            (ModPath, "package-v1"),
            (ExtraPath, "package-extra"));
        var mod = ProfileFile(profile, ModPath);

        var intact = await RecipeVerify.VerifyAsync(runtime, pack, null);
        intact.ChecksKind.Should().Be("files");
        intact.Checked.Should().BeGreaterThanOrEqualTo(2);
        intact.Findings.Should().NotContain(finding =>
            finding.Path != null && finding.Path.EndsWith("Mod.dll", StringComparison.Ordinal));

        File.WriteAllText(mod, "user-tampered");

        var tampered = await RecipeVerify.VerifyAsync(runtime, pack, "install");
        tampered.Findings.Should().Contain(finding =>
            finding.Kind == "mismatch"
            && finding.Path != null
            && finding.Path.EndsWith("Mod.dll", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RepairRestoresOnlyAffectedFilesAndNeverTouchesUserConfig()
    {
        using var temp = new RecipeCapabilitiesTests.TempRoot();
        var zip = Zip(
            ("plugins/Mod.dll", "package-v1"),
            ("plugins/Extra.dll", "package-extra-replacement"),
            ("config/Author-Mod.cfg", "package-config"));
        var client = new TestThunderstoreClient(zip);
        var runtime = RecipeCapabilitiesTests.Runtime(
            temp.Path,
            allowEffects: true,
            sourceFactory: _ => RecipeTestProviders.Source(client));
        var pack = runtime.Find("repo")!;
        var profile = SeedProfile(
            runtime,
            pack,
            (ModPath, "package-v1"),
            (ExtraPath, "package-extra"),
            (ConfigPath, "config-v1"));
        File.WriteAllText(ProfileFile(profile, ModPath), "user-tampered");
        File.WriteAllText(ProfileFile(profile, ConfigPath), "user-config");

        var result = await RecipeVerify.RepairAsync(
            runtime,
            pack,
            new GameRepairRequest(InstanceId: "install", Confirmed: true, AllowDownload: true));

        client.RequestedVersion.Should().Be("1.0.0");
        File.ReadAllText(ProfileFile(profile, ModPath)).Should().Be("package-v1");
        File.ReadAllText(ProfileFile(profile, ExtraPath)).Should().Be("package-extra");
        File.ReadAllText(ProfileFile(profile, ConfigPath)).Should().Be("user-config");
        result.Repaired.Should().BeGreaterThan(0);
        result.ChecksKind.Should().Be("files");
        result.Warnings.Should().Contain(warning =>
            warning.Contains(RecipeVerify.ConfigEdited, StringComparison.Ordinal));
    }

    [Fact]
    public async Task RepairWithoutDownloadLeavesTheProfileUntouched()
    {
        using var temp = new RecipeCapabilitiesTests.TempRoot();
        var runtime = RecipeCapabilitiesTests.Runtime(temp.Path, allowEffects: true);
        var pack = runtime.Find("repo")!;
        var profile = SeedProfile(runtime, pack, (ModPath, "package-v1"));
        var mod = ProfileFile(profile, ModPath);
        File.WriteAllText(mod, "user-tampered");

        var result = await RecipeVerify.RepairAsync(
            runtime,
            pack,
            new GameRepairRequest(InstanceId: "install", Confirmed: true, AllowDownload: false));

        File.ReadAllText(mod).Should().Be("user-tampered");
        result.Findings.Should().Contain(finding =>
            finding.Kind == "mismatch"
            && finding.Path != null
            && finding.Path.EndsWith("Mod.dll", StringComparison.Ordinal));
        result.Warnings.Should().Contain(warning =>
            warning.Contains("--allow-download", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RepairRequiresConfirmationAndAConfinedInstance()
    {
        using var temp = new RecipeCapabilitiesTests.TempRoot();
        var runtime = RecipeCapabilitiesTests.Runtime(temp.Path, allowEffects: true);
        var pack = runtime.Find("repo")!;

        await FluentActions.Awaiting(() => RecipeVerify.VerifyAsync(runtime, pack, "other"))
            .Should().ThrowAsync<GameUpdateException>()
            .Where(exception => exception.Code == GameUpdateErrorCodes.NoInstance);

        await FluentActions.Awaiting(() => RecipeVerify.RepairAsync(
                runtime,
                pack,
                new GameRepairRequest(InstanceId: "install", Confirmed: false)))
            .Should().ThrowAsync<GameUpdateException>()
            .Where(exception => exception.Code == GameUpdateErrorCodes.ConfirmationRequired);
    }

    [Fact]
    public async Task VerifyAcceptsCanonicalProfileInstanceAndRefusesUnknownTargets()
    {
        using var temp = new RecipeCapabilitiesTests.TempRoot();
        var runtime = RecipeCapabilitiesTests.Runtime(temp.Path, allowEffects: true);
        var pack = runtime.Find("repo")!;
        SeedProfile(runtime, pack, (ModPath, "package-v1"));

        var result = await RecipeVerify.VerifyAsync(runtime, pack, $"{pack.Id}/default");

        result.InstanceId.Should().Be($"{pack.Id}/default");
        result.Findings.Should().NotContain(finding =>
            finding.Path != null && finding.Path.EndsWith("Mod.dll", StringComparison.Ordinal));
        await FluentActions.Awaiting(() => RecipeVerify.VerifyAsync(
                runtime, pack, $"{pack.Id}/missing"))
            .Should().ThrowAsync<GameUpdateException>()
            .Where(exception => exception.Code == GameUpdateErrorCodes.NoInstance);
        await FluentActions.Awaiting(() => RecipeVerify.VerifyAsync(
                runtime, pack, "other-pack/default"))
            .Should().ThrowAsync<GameUpdateException>()
            .Where(exception => exception.Code == GameUpdateErrorCodes.NoInstance);
    }

    private static string SeedProfile(
        RecipeRuntime runtime,
        GamePack pack,
        params (string Path, string Content)[] files)
    {
        var launcherRoot = runtime.LayoutRoot(pack);
        var profile = Path.Combine(launcherRoot, "profiles", "default");
        Directory.CreateDirectory(profile);
        var managed = files
            .Select(file => new ManagedFile(file.Path, Hash(Utf8(file.Content))))
            .ToArray();
        var document = new ProfileDocument(
            [new InstalledPackage("Author", "Mod", "1.0.0", [], true, managed)])
        {
            Name = "default",
        };
        File.WriteAllBytes(
            Path.Combine(profile, "profile.json"),
            JsonSerializer.SerializeToUtf8Bytes(document, AtomicFile.JsonOptions));
        File.WriteAllText(Path.Combine(launcherRoot, "active-profile"), "default");
        foreach (var (path, content) in files)
            WriteProfileFile(profile, path, content);
        return profile;
    }

    private static string ProfileFile(string profile, string relative) =>
        PathSafety.CombineWithin(profile, relative);

    private static void WriteProfileFile(string profile, string relative, string content)
    {
        var path = ProfileFile(profile, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private static byte[] Utf8(string value) => Encoding.UTF8.GetBytes(value);

    private static string Hash(byte[] bytes) =>
        Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static byte[] Zip(params (string Path, string Content)[] entries)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, content) in entries)
            {
                var entry = archive.CreateEntry(path);
                using var writer = new StreamWriter(entry.Open());
                writer.Write(content);
            }
        }
        return stream.ToArray();
    }
}

/// <summary>A hermetic package client: it answers one exact version and one archive, and records
/// what the repair path asked for.</summary>
internal sealed class TestThunderstoreClient(byte[] archive) : IThunderstoreClient
{
    internal string? RequestedVersion { get; private set; }

    public Task<ThunderstoreSearchPage> SearchAsync(
        string query,
        int limit,
        CancellationToken ct) => throw new NotSupportedException();

    public Task<ThunderstorePackageVersion> GetLatestAsync(
        string @namespace,
        string name,
        CancellationToken ct) => throw new NotSupportedException();

    public Task<ThunderstorePackageVersion> GetVersionAsync(
        string @namespace,
        string name,
        string version,
        CancellationToken ct)
    {
        RequestedVersion = version;
        return Task.FromResult(new ThunderstorePackageVersion(
            @namespace,
            name,
            version,
            null,
            "https://example.invalid/package.zip",
            [],
            null));
    }

    public Task<ThunderstoreDownload> DownloadAsync(
        ThunderstorePackageVersion version,
        CancellationToken ct) =>
        Task.FromResult(new ThunderstoreDownload(
            archive,
            Convert.ToHexStringLower(SHA256.HashData(archive)),
            archive.Length,
            version.DownloadUrl));
}

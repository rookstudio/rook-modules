using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Re.Contracts.Commands;
using Re.GameFamilies.Loaders;
using Re.Vocab.Core;

namespace Re.Module.Recipes.Tests;

/// <summary>A portable profile archive may carry only files a package records, at safe relative
/// paths, with bytes that match the recorded digest. Ownership is validated before any write.</summary>
public sealed class RecipeProfileArchiveTests
{
    [Fact]
    public void ArchiveRefusesTraversalUnlistedFilesAndBadDigests()
    {
        var bytes = new byte[] { 1, 2, 3 };
        var digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var archive = new RecipeProfileArchive
        {
            Schema = RecipeProfileArchive.SupportedSchema,
            PackId = "repo",
            Family = "bepinex-thunderstore/v1",
            Name = "default",
            Files =
            [
                new RecipeProfileArchiveFile("../escape", digest, Convert.ToBase64String(bytes)),
                new RecipeProfileArchiveFile("plugins/a.dll", new string('0', 64), "AQID"),
                new RecipeProfileArchiveFile("orphan.txt", digest, Convert.ToBase64String(bytes)),
            ],
            Packages =
            [
                new InstalledPackage(
                    "Author",
                    "Mod",
                    "1.0.0",
                    [],
                    true,
                    [
                        new ManagedFile("../escape", digest),
                        new ManagedFile("plugins/a.dll", new string('0', 64)),
                    ]),
            ],
        };

        var errors = archive.Validate("repo", "bepinex-thunderstore/v1", "default");

        errors.Should().Contain(error => error.Contains("not a normalized relative path"));
        errors.Should().Contain(error => error.Contains("does not match its SHA-256"));
        errors.Should().Contain(error => error.Contains("orphan.txt"));
    }

    [Fact]
    public void ArchiveRefusesAPackOrProfileMismatch()
    {
        var archive = new RecipeProfileArchive
        {
            Schema = RecipeProfileArchive.SupportedSchema,
            PackId = "repo",
            Family = "bepinex-thunderstore/v1",
            Name = "default",
            Files = [],
            Packages = [],
        };

        var errors = archive.Validate("valheim", "melonloader-thunderstore/v1", "other");

        errors.Should().Contain(error => error.Contains("archive pack"));
        errors.Should().Contain(error => error.Contains("archive family"));
    }

    [Fact]
    public async Task ImportReplaceFailureKeepsTheExistingProfileAndRemovesStaging()
    {
        using var root = new TempRoot();
        Directory.CreateDirectory(root.Path);
        using var http = new HttpClient();
        var runtime = RecipeTestRuntime.Create(root.Path, http);
        var pack = RecipeTestRuntime.Pack(runtime);
        var context = runtime.InspectContext(pack);
        context.Profiles.Create("replaced");
        var oldDocument = context.Profiles.Read("replaced");
        var sentinel = Path.Combine(
            context.Layout.ProfileRoot("replaced"), "old.txt");
        File.WriteAllText(sentinel, "sentinel");
        var first = Encoding.UTF8.GetBytes("one");
        var second = Encoding.UTF8.GetBytes("two");
        var archive = new RecipeProfileArchive
        {
            Schema = RecipeProfileArchive.SupportedSchema,
            PackId = pack.Id,
            Family = pack.Family,
            Name = "replaced",
            Files =
            [
                new RecipeProfileArchiveFile(
                    "a",
                    Convert.ToHexStringLower(SHA256.HashData(first)),
                    Convert.ToBase64String(first)),
                new RecipeProfileArchiveFile(
                    "a/b",
                    Convert.ToHexStringLower(SHA256.HashData(second)),
                    Convert.ToBase64String(second)),
            ],
            Packages =
            [
                new InstalledPackage(
                    "Author",
                    "One",
                    "1.0.0",
                    [],
                    true,
                    [new ManagedFile("a", Convert.ToHexStringLower(SHA256.HashData(first)))]),
                new InstalledPackage(
                    "Author",
                    "Two",
                    "1.0.0",
                    [],
                    true,
                    [new ManagedFile("a/b", Convert.ToHexStringLower(SHA256.HashData(second)))]),
            ],
            LoadOrder = [],
        };
        var source = WriteArchive(root.Path, archive);
        var command = new RecipeCommandSource(runtime);

        var outcome = await command.ExecuteAsync(new DynamicCommandInvocation(
            "recipe/recipe.profiles.import",
            new Dictionary<string, object?>
            {
                ["id"] = pack.Id,
                ["file"] = source,
                ["allow-write"] = true,
                ["replace"] = true,
                ["yes"] = true,
            },
            [],
            false));

        outcome.Should().BeAssignableTo<ICommandOutcome>().Which.Succeeded.Should().BeFalse();
        File.ReadAllText(sentinel).Should().Be("sentinel");
        context.Profiles.Read("replaced").Should().BeEquivalentTo(oldDocument);
        Directory.GetDirectories(context.Layout.LauncherRoot, ".profile-staging-*")
            .Should().BeEmpty();
    }

    [Fact]
    public async Task ImportReplaceSwapsInTheNewProfileAndRemovesOldFiles()
    {
        using var root = new TempRoot();
        Directory.CreateDirectory(root.Path);
        using var http = new HttpClient();
        var runtime = RecipeTestRuntime.Create(root.Path, http);
        var pack = RecipeTestRuntime.Pack(runtime);
        var context = runtime.InspectContext(pack);
        context.Profiles.Create("replaced");
        var sentinel = Path.Combine(
            context.Layout.ProfileRoot("replaced"), "old.txt");
        File.WriteAllText(sentinel, "sentinel");
        var first = Encoding.UTF8.GetBytes("one");
        var second = Encoding.UTF8.GetBytes("two");
        var archive = new RecipeProfileArchive
        {
            Schema = RecipeProfileArchive.SupportedSchema,
            PackId = pack.Id,
            Family = pack.Family,
            Name = "replaced",
            Files =
            [
                new RecipeProfileArchiveFile(
                    "plugins/a.dll",
                    Convert.ToHexStringLower(SHA256.HashData(first)),
                    Convert.ToBase64String(first)),
                new RecipeProfileArchiveFile(
                    "plugins/b.dll",
                    Convert.ToHexStringLower(SHA256.HashData(second)),
                    Convert.ToBase64String(second)),
            ],
            Packages =
            [
                new InstalledPackage(
                    "Author",
                    "One",
                    "1.0.0",
                    [],
                    true,
                    [
                        new ManagedFile(
                            "plugins/a.dll",
                            Convert.ToHexStringLower(SHA256.HashData(first))),
                        new ManagedFile(
                            "plugins/b.dll",
                            Convert.ToHexStringLower(SHA256.HashData(second))),
                    ]),
            ],
            LoadOrder = [],
        };
        var source = WriteArchive(root.Path, archive);
        var command = new RecipeCommandSource(runtime);

        var outcome = await command.ExecuteAsync(new DynamicCommandInvocation(
            "recipe/recipe.profiles.import",
            new Dictionary<string, object?>
            {
                ["id"] = pack.Id,
                ["file"] = source,
                ["allow-write"] = true,
                ["replace"] = true,
                ["yes"] = true,
            },
            [],
            false));

        outcome.Should().BeAssignableTo<ICommandOutcome>().Which.Succeeded.Should().BeTrue();
        File.Exists(sentinel).Should().BeFalse();
        File.ReadAllText(Path.Combine(
            context.Layout.ProfileRoot("replaced"), "plugins/a.dll")).Should().Be("one");
        File.ReadAllText(Path.Combine(
            context.Layout.ProfileRoot("replaced"), "plugins/b.dll")).Should().Be("two");
        context.Profiles.Read("replaced").Packages.Should().ContainSingle(
            package => package.Key == "Author/One");
    }

    private static string WriteArchive(string root, RecipeProfileArchive archive)
    {
        var path = Path.Combine(root, Guid.NewGuid().ToString("N") + ".rlprofile");
        File.WriteAllBytes(
            path,
            JsonSerializer.SerializeToUtf8Bytes(archive, RecipeProfileArchiveJson.Options));
        return path;
    }

    private sealed class TempRoot : IDisposable
    {
        internal string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "recipes-profile-archive-" + Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Path))
                    Directory.Delete(Path, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }
}

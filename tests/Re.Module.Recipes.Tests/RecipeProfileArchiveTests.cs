using System.Security.Cryptography;
using FluentAssertions;
using Re.GameFamilies.Loaders;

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
}

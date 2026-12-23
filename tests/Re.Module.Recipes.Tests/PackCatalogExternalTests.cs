using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Re.Product;

namespace Re.Module.Recipes.Tests;

/// <summary>A separately shipped feed is admitted only when the host verifies the exact index
/// bytes, the pack matches its index digest, and the pack is not revoked.</summary>
public sealed class PackCatalogExternalTests
{
    [Fact]
    public void SignedExternalPackIsAdmittedAndTamperingIsRefused()
    {
        var root = Path.Combine(
            Path.GetTempPath(), "re-external-packs", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(root);
        try
        {
            var pack = PackCatalog.LoadEmbedded(typeof(RecipesModule).Assembly, RecipeTestProviders.Vocabulary).Find("repo")!;
            var bytes = JsonSerializer.SerializeToUtf8Bytes(pack, GamePackJson.Options);
            var digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
            var index = JsonSerializer.SerializeToUtf8Bytes(new
            {
                schema = 1,
                packs = new[]
                {
                    new { id = pack.Id, version = pack.Version, sha256 = digest, file = "repo.json" },
                },
            });
            File.WriteAllBytes(Path.Combine(root, "repo.json"), bytes);
            File.WriteAllBytes(Path.Combine(root, "index.json"), index);
            File.WriteAllText(Path.Combine(root, "index.sig"), "signed");
            var admission = new FakeAdmission();

            var catalog = PackCatalog.LoadExternal(root, admission, RecipeTestProviders.Vocabulary);

            catalog.Errors.Should().BeEmpty();
            catalog.IsTrusted.Should().BeTrue();
            catalog.Find("repo")!.Trusted.Should().BeTrue();
            catalog.Find("repo")!.AdmissionDigest.Should().Be(digest);

            File.WriteAllBytes(Path.Combine(root, "repo.json"), bytes[..^1]);
            PackCatalog.LoadExternal(root, admission, RecipeTestProviders.Vocabulary).Find("repo").Should().BeNull();
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ExternalPackCannotClaimAnotherStorageRoot()
    {
        var root = Path.Combine(
            Path.GetTempPath(), "re-external-packs", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(root);
        try
        {
            var pack = PackCatalog.LoadEmbedded(typeof(RecipesModule).Assembly, RecipeTestProviders.Vocabulary).Find("repo")!;
            var changed = pack with
            {
                Game = pack.Game with { StorageKey = "valheim" },
            };
            var bytes = JsonSerializer.SerializeToUtf8Bytes(changed, GamePackJson.Options);
            var digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
            File.WriteAllBytes(Path.Combine(root, "repo.json"), bytes);
            File.WriteAllBytes(
                Path.Combine(root, "index.json"),
                JsonSerializer.SerializeToUtf8Bytes(new
                {
                    schema = 1,
                    packs = new[]
                    {
                        new
                        {
                            id = pack.Id,
                            version = pack.Version,
                            sha256 = digest,
                            file = "repo.json",
                        },
                    },
                }));
            File.WriteAllText(Path.Combine(root, "index.sig"), "signed");

            var catalog = PackCatalog.LoadExternal(root, new FakeAdmission(), RecipeTestProviders.Vocabulary);

            catalog.Find("repo").Should().BeNull();
            catalog.Errors.Should().Contain(error => error.Contains("storageKey"));
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void RefusedSignatureOrRevocationAdmitsNothing()
    {
        var root = Path.Combine(
            Path.GetTempPath(), "re-external-packs", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(root);
        try
        {
            File.WriteAllBytes(Path.Combine(root, "index.json"), "{}"u8.ToArray());
            File.WriteAllText(Path.Combine(root, "index.sig"), "bad");
            PackCatalog.LoadExternal(root, new FakeAdmission { SignatureError = "bad key" }, RecipeTestProviders.Vocabulary)
                .Packs.Should().BeEmpty();
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void NewerTrustedExternalPackReplacesTheEmbeddedPack()
    {
        var basePack = PackCatalog.LoadEmbedded(typeof(RecipesModule).Assembly, RecipeTestProviders.Vocabulary).Find("repo")!;
        var embedded = EmbeddedCatalog(basePack with { Version = "1.0.0" });
        var root = TempRoot();
        try
        {
            var external = ExternalFeed(
                root, basePack with { Version = "1.1.0" });

            var combined = PackCatalog.Combine(embedded, external);

            combined.Errors.Should().BeEmpty();
            var pack = combined.Find("repo")!;
            pack.Version.Should().Be("1.1.0");
            pack.External.Should().BeTrue();
            pack.AdmissionDigest.Should().NotBeNullOrEmpty();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("1.0.0")]
    [InlineData("0.9.0")]
    public void EqualOrOlderExternalPackKeepsTheEmbeddedPack(string externalVersion)
    {
        var basePack = PackCatalog.LoadEmbedded(typeof(RecipesModule).Assembly, RecipeTestProviders.Vocabulary).Find("repo")!;
        var embedded = EmbeddedCatalog(basePack with { Version = "1.0.0" });
        var root = TempRoot();
        try
        {
            var external = ExternalFeed(root, basePack with { Version = externalVersion });

            var combined = PackCatalog.Combine(embedded, external);

            var pack = combined.Find("repo")!;
            pack.Version.Should().Be("1.0.0");
            pack.External.Should().BeFalse();
            combined.Errors.Should().Contain(error =>
                error.Contains("external version", StringComparison.Ordinal)
                && error.Contains("the embedded pack stays", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ExternalPackWithAnotherPacksStorageRootIsRefused()
    {
        var basePack = PackCatalog.LoadEmbedded(typeof(RecipesModule).Assembly, RecipeTestProviders.Vocabulary).Find("repo")!;
        var embedded = EmbeddedCatalog(
            basePack with { Game = basePack.Game with { StorageKey = "extra" } });
        var root = TempRoot();
        try
        {
            var external = ExternalFeed(
                root,
                basePack with
                {
                    Id = "extra",
                    Version = "9.0.0",
                    Game = basePack.Game with { StorageKey = "extra" },
                });

            var combined = PackCatalog.Combine(embedded, external);

            combined.Find("extra").Should().BeNull();
            combined.Find("repo").Should().NotBeNull();
            combined.Errors.Should().Contain(error =>
                error.Contains("storage root", StringComparison.Ordinal)
                && error.Contains("storage root 'extra'", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void CombinedCatalogLooksUpPacksAndRegistrationsAcrossEmbeddedAndExternal()
    {
        var basePack = PackCatalog.LoadEmbedded(
            typeof(RecipesModule).Assembly, RecipeTestProviders.Vocabulary).Find("repo")!;
        var embedded = EmbeddedCatalog(
            basePack with { Version = "1.0.0" },
            basePack with
            {
                Id = "alpha",
                Version = "1.0.0",
                Game = basePack.Game with { StorageKey = "alpha" },
            });
        var root = TempRoot();
        try
        {
            var external = ExternalFeed(
                root,
                basePack with { Version = "1.1.0" },
                basePack with
                {
                    Id = "gamma",
                    Version = "2.0.0",
                    Game = basePack.Game with { StorageKey = "gamma" },
                });

            var combined = PackCatalog.Combine(embedded, external);

            combined.Errors.Should().BeEmpty();
            combined.Packs.Select(pack => pack.Id).Should().Equal("alpha", "gamma", "repo");
            combined.Registrations.Select(registration => registration.Id)
                .Should().Equal(combined.Packs.Select(pack => pack.Id));
            foreach (var id in new[] { "alpha", "gamma", "repo" })
            {
                combined.Find(id)!.Id.Should().Be(id);
                combined.FindRegistration(id)!.Id.Should().Be(id);
            }
            var repo = combined.FindRegistration("repo")!;
            repo.Version.Should().Be("1.1.0");
            repo.External.Should().BeTrue();
            repo.Trusted.Should().BeTrue();
            repo.AdmissionDigest.Should().NotBeNullOrEmpty();
            combined.Find("missing").Should().BeNull();
            combined.FindRegistration("missing").Should().BeNull();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static PackCatalog EmbeddedCatalog(params GamePack[] packs) =>
        PackCatalog.LoadDocuments(
            packs.Select(pack =>
                ($"{pack.Id}.json", JsonSerializer.Serialize(pack, GamePackJson.Options))),
            RecipeTestProviders.Vocabulary);

    private static PackCatalog ExternalFeed(string root, params GamePack[] packs)
    {
        var entries = new List<object>();
        foreach (var pack in packs)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(pack, GamePackJson.Options);
            var name = $"{pack.Id}.json";
            File.WriteAllBytes(Path.Combine(root, name), bytes);
            entries.Add(new
            {
                id = pack.Id,
                version = pack.Version,
                sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)),
                file = name,
            });
        }
        File.WriteAllBytes(
            Path.Combine(root, "index.json"),
            JsonSerializer.SerializeToUtf8Bytes(new { schema = 1, packs = entries }));
        File.WriteAllText(Path.Combine(root, "index.sig"), "signed");
        return PackCatalog.LoadExternal(root, new FakeAdmission(), RecipeTestProviders.Vocabulary);
    }

    private static string TempRoot()
    {
        var root = Path.Combine(
            Path.GetTempPath(), "re-external-packs", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(root);
        return root;
    }

    private sealed class FakeAdmission : IPackAdmission
    {
        public string? SignatureError { get; init; }
        public string? Revoked { get; init; }

        public string? VerifyDocument(byte[] document, string? signatureBase64) => SignatureError;

        public string? RevocationReason(string id, string version, string sha256) => Revoked;
    }
}

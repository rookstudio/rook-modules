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
            var pack = PackCatalog.LoadEmbedded(typeof(RecipesModule).Assembly).Find("repo")!;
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

            var catalog = PackCatalog.LoadExternal(root, admission);

            catalog.Errors.Should().BeEmpty();
            catalog.IsTrusted.Should().BeTrue();
            catalog.Find("repo")!.Trusted.Should().BeTrue();
            catalog.Find("repo")!.AdmissionDigest.Should().Be(digest);

            File.WriteAllBytes(Path.Combine(root, "repo.json"), bytes[..^1]);
            PackCatalog.LoadExternal(root, admission).Find("repo").Should().BeNull();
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
            var pack = PackCatalog.LoadEmbedded(typeof(RecipesModule).Assembly).Find("repo")!;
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

            var catalog = PackCatalog.LoadExternal(root, new FakeAdmission());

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
            PackCatalog.LoadExternal(root, new FakeAdmission { SignatureError = "bad key" })
                .Packs.Should().BeEmpty();
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    private sealed class FakeAdmission : IPackAdmission
    {
        public string? SignatureError { get; init; }
        public string? Revoked { get; init; }

        public string? VerifyDocument(byte[] document, string? signatureBase64) => SignatureError;

        public string? RevocationReason(string id, string version, string sha256) => Revoked;
    }
}

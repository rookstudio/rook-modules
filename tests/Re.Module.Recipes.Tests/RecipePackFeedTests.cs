using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using FluentAssertions;
using Re.Contracts.Commands;
using Re.Product;

namespace Re.Module.Recipes.Tests;

/// <summary>A feed update is admitted through the same signed index as a runtime load, copied to
/// an immutable generation, and activated only by a state pointer. Rollback switches to a
/// previously admitted generation; downgrades and removals are refused as updates.</summary>
public sealed class RecipePackFeedTests
{
    [Fact]
    public async Task UpdateCopiesAndActivatesASignedGeneration()
    {
        using var root = new TempRoot();
        var admission = new FakeAdmission();
        var basePack = BasePack();
        var feed = WriteFeed(root.Path, "feed-v9", basePack with { Version = "9.0.0" });
        var manager = new RecipePackFeed(DataRoot(root.Path), admission, RecipeTestProviders.Vocabulary);

        var check = await manager.CheckAsync(feed);
        var change = await manager.UpdateAsync(feed, allowWrite: true, yes: true);

        check.CanApply.Should().BeTrue();
        check.Rows.Should().ContainSingle()
            .Which.Action.Should().Be("update");
        change.Succeeded.Should().BeTrue(change.Detail);
        change.RestartRequired.Should().BeTrue();
        change.Active.Should().NotBeNull();
        var active = PackFeedLayout.ActiveDirectory(DataRoot(root.Path));
        active.Should().Be(Path.Combine(
            PackFeedLayout.GenerationsRoot(DataRoot(root.Path)), change.Active!));
        PackCatalog.LoadExternal(active, admission, RecipeTestProviders.Vocabulary).Find("repo")!.Version
            .Should().Be("9.0.0");
        var generations = await manager.ListAsync();
        generations.Should().ContainSingle(generation =>
            generation.Id == change.Active && generation.Active && generation.Packs == 1);
    }

    [Fact]
    public async Task RollbackReturnsToThePreviousGeneration()
    {
        using var root = new TempRoot();
        var admission = new FakeAdmission();
        var basePack = BasePack();
        var manager = new RecipePackFeed(DataRoot(root.Path), admission, RecipeTestProviders.Vocabulary);
        var first = WriteFeed(root.Path, "feed-v9", basePack with { Version = "9.0.0" });
        var second = WriteFeed(root.Path, "feed-v10", basePack with { Version = "9.1.0" });
        var firstChange = await manager.UpdateAsync(first, true, true);
        firstChange.Succeeded.Should().BeTrue();
        var installed = await manager.UpdateAsync(second, true, true);
        installed.Succeeded.Should().BeTrue(installed.Detail);

        var rolledBack = await manager.RollbackAsync(null, allowWrite: true, yes: true);

        rolledBack.Succeeded.Should().BeTrue(rolledBack.Detail);
        rolledBack.RestartRequired.Should().BeTrue();
        rolledBack.Active.Should().Be(firstChange.Active);
        var active = PackFeedLayout.ActiveDirectory(DataRoot(root.Path));
        PackCatalog.LoadExternal(active, admission, RecipeTestProviders.Vocabulary).Find("repo")!.Version
            .Should().Be("9.0.0");
    }

    [Fact]
    public async Task UpdateRefusesADowngradeAndPointsAtRollback()
    {
        using var root = new TempRoot();
        var admission = new FakeAdmission();
        var basePack = BasePack();
        var manager = new RecipePackFeed(DataRoot(root.Path), admission, RecipeTestProviders.Vocabulary);
        var first = WriteFeed(root.Path, "feed-v9", basePack with { Version = "9.0.0" });
        var second = WriteFeed(root.Path, "feed-v10", basePack with { Version = "9.1.0" });
        (await manager.UpdateAsync(first, true, true)).Succeeded.Should().BeTrue();
        (await manager.UpdateAsync(second, true, true)).Succeeded.Should().BeTrue();

        var check = await manager.CheckAsync(first);
        var change = await manager.UpdateAsync(first, true, true);

        check.CanApply.Should().BeFalse();
        check.Errors.Should().Contain(error => error.Contains("down to"));
        change.Succeeded.Should().BeFalse();
        change.Code.Should().Be(RecipeFeedCodes.Downgrade);
    }

    [Fact]
    public async Task UpdateRefusesRemovingAnExternalPack()
    {
        using var root = new TempRoot();
        var admission = new FakeAdmission();
        var basePack = BasePack();
        var valheim = PackCatalog.LoadEmbedded(typeof(RecipesModule).Assembly, RecipeTestProviders.Vocabulary).Find("valheim")!;
        var manager = new RecipePackFeed(DataRoot(root.Path), admission, RecipeTestProviders.Vocabulary);
        var both = WriteFeed(
            root.Path, "feed-both",
            basePack with { Version = "9.0.0" },
            valheim with { Version = "9.0.0" });
        var onlyRepo = WriteFeed(root.Path, "feed-repo", basePack with { Version = "9.1.0" });
        (await manager.UpdateAsync(both, true, true)).Succeeded.Should().BeTrue();

        var check = await manager.CheckAsync(onlyRepo);
        var change = await manager.UpdateAsync(onlyRepo, true, true);

        check.CanApply.Should().BeFalse();
        check.Rows.Should().Contain(row => row.Id == "valheim" && row.Action == "remove");
        change.Succeeded.Should().BeFalse();
        change.Code.Should().Be(RecipeFeedCodes.Downgrade);
    }

    [Fact]
    public async Task LegacyFlatFeedIsIgnoredByTheGenerationStore()
    {
        using var root = new TempRoot();
        var admission = new FakeAdmission();
        var basePack = BasePack();
        var data = DataRoot(root.Path);
        var legacy = WriteFeed(
            data, "recipe-packs", basePack with { Version = "10.0.0" });
        var manager = new RecipePackFeed(data, admission, RecipeTestProviders.Vocabulary);
        var next = WriteFeed(root.Path, "feed-v91", basePack with { Version = "9.1.0" });

        PackFeedLayout.ActiveDirectory(data).Should().Be(
            Path.Combine(PackFeedLayout.Root(data), ".empty"));
        PackFeedLayout.ActiveGeneration(data).Should().BeNull();
        (await manager.ListAsync()).Should().BeEmpty();

        var check = await manager.CheckAsync(next);
        var change = await manager.UpdateAsync(next, true, true);
        var rolledBack = await manager.RollbackAsync(null, true, true);

        check.CanApply.Should().BeTrue(check.Errors.FirstOrDefault());
        check.Rows.Should().ContainSingle().Which.Action.Should().Be("update");
        change.Succeeded.Should().BeTrue(change.Detail);
        change.Previous.Should().BeNull("a flat legacy feed is not a recorded generation");
        rolledBack.Succeeded.Should().BeFalse();
        rolledBack.Code.Should().Be(RecipeFeedCodes.NoPrevious);
        PackCatalog.LoadExternal(
                PackFeedLayout.ActiveDirectory(data), admission,
                RecipeTestProviders.Vocabulary)
            .Find("repo")!.Version.Should().Be("9.1.0");
        Directory.Exists(legacy).Should().BeTrue("the legacy files are left untouched");
    }

    [Fact]
    public async Task FeedInstallGenerationStoreIsReadByCheckUpdateAndRollback()
    {
        using var root = new TempRoot();
        var admission = new FakeAdmission();
        var basePack = BasePack();
        var data = DataRoot(root.Path);
        var firstSource = WriteFeed(root.Path, "feed-v9", basePack with { Version = "9.0.0" });
        var secondSource = WriteFeed(root.Path, "feed-v91", basePack with { Version = "9.1.0" });
        var firstId = WriteInstalledGeneration(data, firstSource, "feed-v9");
        var manager = new RecipePackFeed(data, admission, RecipeTestProviders.Vocabulary);

        PackFeedLayout.ActiveDirectory(data).Should().Be(
            Path.Combine(PackFeedLayout.GenerationsRoot(data), firstId));
        var installed = await manager.ListAsync();
        installed.Should().ContainSingle(generation =>
            generation.Id == firstId && generation.Active && generation.Packs == 1);

        var sameCheck = await manager.CheckAsync(firstSource);
        var check = await manager.CheckAsync(secondSource);
        var update = await manager.UpdateAsync(secondSource, true, true);
        var updatedListing = await manager.ListAsync();
        var rollback = await manager.RollbackAsync(null, true, true);
        var rolledBackCheck = await manager.CheckAsync(firstSource);

        sameCheck.CanApply.Should().BeTrue(sameCheck.Errors.FirstOrDefault());
        sameCheck.Rows.Should().ContainSingle().Which.Action.Should().Be("same");
        check.CanApply.Should().BeTrue(check.Errors.FirstOrDefault());
        check.Rows.Should().ContainSingle().Which.Action.Should().Be("update");
        update.Succeeded.Should().BeTrue(update.Detail);
        update.Previous.Should().Be(firstId);
        update.Active.Should().NotBe(firstId);
        updatedListing.Should().Contain(generation =>
            generation.Id == firstId && generation.Previous);
        updatedListing.Should().Contain(generation =>
            generation.Id == update.Active && generation.Active);
        rollback.Succeeded.Should().BeTrue(rollback.Detail);
        rollback.Active.Should().Be(firstId);
        rollback.Previous.Should().Be(update.Active);
        rolledBackCheck.CanApply.Should().BeTrue(rolledBackCheck.Errors.FirstOrDefault());
        rolledBackCheck.Rows.Should().ContainSingle().Which.Action.Should().Be("same");
        PackCatalog.LoadExternal(
                PackFeedLayout.ActiveDirectory(data), admission,
                RecipeTestProviders.Vocabulary)
            .Find("repo")!.Version.Should().Be("9.0.0");
    }

    [Fact]
    public async Task CommandSourceChecksAndUpdatesAFeedInstallGeneration()
    {
        using var root = new TempRoot();
        using var http = new HttpClient();
        var admission = new FakeAdmission();
        var basePack = BasePack();
        var runtime = RecipeTestRuntime.Create(root.Path, http, admission: admission);
        var data = runtime.Paths.Data;
        var firstSource = WriteFeed(root.Path, "feed-v9", basePack with { Version = "9.0.0" });
        var secondSource = WriteFeed(root.Path, "feed-v91", basePack with { Version = "9.1.0" });
        var firstId = WriteInstalledGeneration(data, firstSource, "feed-v9");
        var source = new RecipeCommandSource(runtime);

        var check = await source.ExecuteAsync(new DynamicCommandInvocation(
            "recipe/recipe.packs.check",
            new Dictionary<string, object?> { ["source"] = secondSource },
            [],
            false));
        var update = await source.ExecuteAsync(new DynamicCommandInvocation(
            "recipe/recipe.packs.update",
            new Dictionary<string, object?>
            {
                ["source"] = secondSource,
                ["allow-write"] = true,
                ["yes"] = true,
            },
            [],
            false));
        var afterUpdate = await source.ExecuteAsync(new DynamicCommandInvocation(
            "recipe/recipe.packs.check",
            new Dictionary<string, object?> { ["source"] = secondSource },
            [],
            false));
        var generations = await source.ExecuteAsync(new DynamicCommandInvocation(
            "recipe/recipe.packs.generations",
            new Dictionary<string, object?>(),
            [],
            false));
        var rollback = await source.ExecuteAsync(new DynamicCommandInvocation(
            "recipe/recipe.packs.rollback",
            new Dictionary<string, object?>
            {
                ["allow-write"] = true,
                ["yes"] = true,
            },
            [],
            false));

        var checkView = check.Should().BeAssignableTo<RecipeFeedCheckView>().Subject;
        checkView.Check.CanApply.Should().BeTrue(checkView.Check.Errors.FirstOrDefault());
        checkView.Check.Rows.Should().ContainSingle().Which.Action.Should().Be("update");
        var updateView = update.Should().BeAssignableTo<RecipeFeedChangeView>().Subject;
        updateView.Change.Succeeded.Should().BeTrue(updateView.Change.Detail);
        updateView.Change.Previous.Should().Be(firstId);
        updateView.Change.Active.Should().NotBe(firstId);
        var afterUpdateView = afterUpdate.Should().BeAssignableTo<RecipeFeedCheckView>().Subject;
        afterUpdateView.Check.Rows.Should().ContainSingle().Which.Action.Should().Be("same");
        var generationView = generations.Should()
            .BeAssignableTo<RecipeFeedGenerationView>().Subject;
        generationView.Generations.Should().Contain(generation =>
            generation.Id == firstId && generation.Previous);
        generationView.Generations.Should().Contain(generation =>
            generation.Id == updateView.Change.Active && generation.Active);
        var rollbackView = rollback.Should().BeAssignableTo<RecipeFeedChangeView>().Subject;
        rollbackView.Change.Succeeded.Should().BeTrue(rollbackView.Change.Detail);
        rollbackView.Change.Active.Should().Be(firstId);
        PackCatalog.LoadExternal(
                PackFeedLayout.ActiveDirectory(data), admission,
                RecipeTestProviders.Vocabulary)
            .Find("repo")!.Version.Should().Be("9.0.0");
    }

    [Fact]
    public async Task AMissingActiveGenerationDoesNotFallBackToTheLegacyFeed()
    {
        using var root = new TempRoot();
        var admission = new FakeAdmission();
        var data = DataRoot(root.Path);
        WriteFeed(data, "recipe-packs", BasePack() with { Version = "9.0.0" });
        var missing = new string('a', 64);
        Directory.CreateDirectory(PackFeedLayout.Root(data));
        File.WriteAllText(
            PackFeedLayout.StatePath(data),
            JsonSerializer.Serialize(new PackFeedState(Active: missing)));
        var manager = new RecipePackFeed(data, admission, RecipeTestProviders.Vocabulary);
        var next = WriteFeed(root.Path, "feed-v10", BasePack() with { Version = "9.1.0" });

        PackFeedLayout.ActiveGeneration(data).Should().BeNull();
        PackFeedLayout.ActiveDirectory(data).Should().Be(
            Path.Combine(PackFeedLayout.Root(data), ".empty"));
        PackCatalog.LoadExternal(
                PackFeedLayout.ActiveDirectory(data), admission,
                RecipeTestProviders.Vocabulary)
            .Packs.Should().BeEmpty();
        var update = await manager.UpdateAsync(next, true, true);
        update.Succeeded.Should().BeFalse();
        update.Code.Should().Be(RecipeFeedCodes.Invalid);
        update.Detail.Should().Contain(missing);
    }

    [Fact]
    public async Task AReleaseArchiveIsExtractedAndAdmitted()
    {
        using var root = new TempRoot();
        var admission = new FakeAdmission();
        var feed = WriteFeed(
            root.Path, "feed-v9", BasePack() with { Version = "9.0.0" }, admission);
        var archive = Path.Combine(root.Path, "recipe-packs-v9.tar.gz");
        File.WriteAllBytes(archive, ArchiveBytes(feed));
        var manager = new RecipePackFeed(DataRoot(root.Path), admission, RecipeTestProviders.Vocabulary);

        var check = await manager.CheckAsync(archive);
        var change = await manager.UpdateAsync(archive, true, true);

        check.CanApply.Should().BeTrue(check.Errors.FirstOrDefault());
        change.Succeeded.Should().BeTrue(change.Detail);
        PackCatalog.LoadExternal(
                PackFeedLayout.ActiveDirectory(DataRoot(root.Path)), admission,
                RecipeTestProviders.Vocabulary)
            .Find("repo")!.Version.Should().Be("9.0.0");
    }

    [Fact]
    public async Task HttpsFeedDownloadsOnlyWithNetworkConsent()
    {
        using var root = new TempRoot();
        var admission = new FakeAdmission();
        var feed = WriteFeed(
            root.Path, "feed-v9", BasePack() with { Version = "9.0.0" }, admission);
        var bytes = ArchiveBytes(feed);
        using var http = new HttpClient(new StubHandler(bytes));
        var manager = new RecipePackFeed(DataRoot(root.Path), admission, RecipeTestProviders.Vocabulary, http);
        const string url = "https://feeds.example.invalid/recipe-packs-v9.tar.gz";

        var refused = await manager.CheckAsync(url);
        var change = await manager.UpdateAsync(url, true, true, allowNetwork: true);

        refused.CanApply.Should().BeFalse();
        refused.Errors.Should().Contain(error => error.Contains(RecipeFeedCodes.Network));
        change.Succeeded.Should().BeTrue(change.Detail);
        PackCatalog.LoadExternal(
                PackFeedLayout.ActiveDirectory(DataRoot(root.Path)), admission,
                RecipeTestProviders.Vocabulary)
            .Find("repo")!.Version.Should().Be("9.0.0");
    }

    [Fact]
    public async Task RefusedSignatureProducesAFeedRefusal()
    {
        using var root = new TempRoot();
        var admission = new FakeAdmission { SignatureError = "bad key" };
        var feed = WriteFeed(
            root.Path, "feed-v9", BasePack() with { Version = "9.0.0" }, admission);
        var manager = new RecipePackFeed(DataRoot(root.Path), admission, RecipeTestProviders.Vocabulary);

        var check = await manager.CheckAsync(feed);
        var change = await manager.UpdateAsync(feed, true, true);

        check.CanApply.Should().BeFalse();
        check.Errors.Should().Contain(error => error.Contains("bad key"));
        change.Succeeded.Should().BeFalse();
        change.Code.Should().Be(RecipeFeedCodes.Signature);
    }

    [Fact]
    public async Task CommandSourceChecksAFeedThroughTheSameManager()
    {
        using var root = new TempRoot();
        using var http = new HttpClient();
        var admission = new FakeAdmission();
        var feed = WriteFeed(
            root.Path, "feed-v9", BasePack() with { Version = "9.0.0" }, admission);
        var runtime = RecipeTestRuntime.Create(root.Path, http, admission: admission);
        var source = new RecipeCommandSource(runtime);

        var result = await source.ExecuteAsync(new DynamicCommandInvocation(
            "recipe/recipe.packs.check",
            new Dictionary<string, object?> { ["source"] = feed },
            [],
            false));

        var view = result.Should().BeAssignableTo<RecipeFeedCheckView>().Subject;
        view.Check.CanApply.Should().BeTrue();
        view.Check.Candidate.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task CurrentCatalogNeverTrustsTamperedCacheBytes()
    {
        using var root = new TempRoot();
        var admission = new FakeAdmission();
        var cache = Path.Combine(root.Path, "cache");
        var baseline = PackCatalog.LoadEmbedded(
            typeof(RecipesModule).Assembly, RecipeTestProviders.Vocabulary, cache);
        Directory.CreateDirectory(cache);
        var mvid = typeof(RecipesModule).Assembly.ManifestModule.ModuleVersionId.ToString("n");
        var cacheFile = Path.Combine(cache, "packs-" + mvid + ".json");
        File.WriteAllText(cacheFile, $$"""
            {
              "schema": 2,
              "mvid": "{{mvid}}",
              "documents": [
                {
                  "name": "Re.Module.Recipes.packs.repo.json",
                  "content": "{\"id\":\"repo\",\"displayName\":\"Tampered\"}"
                }
              ]
            }
            """);

        var feed = WriteFeed(root.Path, "feed-v10", BasePack() with { Version = "9.1.0" });
        var manager = new RecipePackFeed(
            DataRoot(root.Path),
            admission,
            RecipeTestProviders.Vocabulary,
            legacyCacheDirectory: cache);

        var check = await manager.CheckAsync(feed);

        check.CanApply.Should().BeTrue(check.Errors.FirstOrDefault());
        check.Rows.Should().ContainSingle().Which.Action.Should().Be("update");
        File.Exists(cacheFile).Should().BeFalse(
            "the current catalog discards persisted pack caches instead of reading them");
        var rebuilt = PackCatalog.LoadEmbedded(
            typeof(RecipesModule).Assembly, RecipeTestProviders.Vocabulary, cache);
        rebuilt.Find("repo")!.DisplayName.Should().Be(baseline.Find("repo")!.DisplayName);
        rebuilt.Find("repo")!.Trusted.Should().BeTrue();
    }

    private static byte[] ArchiveBytes(string feed)
    {
        using var buffer = new MemoryStream();
        using (var gzip = new GZipStream(buffer, CompressionLevel.SmallestSize, leaveOpen: true))
        using (var tar = new TarWriter(gzip, TarEntryFormat.Pax))
        {
            foreach (var path in Directory.EnumerateFiles(feed))
                tar.WriteEntry(path, Path.GetFileName(path));
        }
        return buffer.ToArray();
    }

    private sealed class StubHandler(byte[] bytes) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            _ = request;
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(bytes),
            });
        }
    }

    private static GamePack BasePack() =>
        PackCatalog.LoadEmbedded(typeof(RecipesModule).Assembly, RecipeTestProviders.Vocabulary).Find("repo")!;

    private static string DataRoot(string root) => Path.Combine(root, "data");

    /// <summary>Writes the exact generation store `rl feed install` writes: an immutable
    /// <c>generations/&lt;index-sha256&gt;</c> tree selected by <c>feed.json</c>.</summary>
    private static string WriteInstalledGeneration(
        string data,
        string sourceDirectory,
        string sourceLabel)
    {
        var index = File.ReadAllBytes(Path.Combine(sourceDirectory, "index.json"));
        var id = Convert.ToHexStringLower(SHA256.HashData(index));
        var root = Path.Combine(data, "recipe-packs");
        var generation = Path.Combine(root, "generations", id);
        Directory.CreateDirectory(generation);
        foreach (var path in Directory.EnumerateFiles(sourceDirectory))
        {
            File.Copy(path, Path.Combine(generation, Path.GetFileName(path)), overwrite: true);
        }
        File.WriteAllBytes(
            Path.Combine(root, "feed.json"),
            JsonSerializer.SerializeToUtf8Bytes(
                new
                {
                    schema = 1,
                    active = id,
                    previous = (string?)null,
                    updatedUtc = "2026-01-01T00:00:00.0000000+00:00",
                    source = sourceLabel,
                },
                new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
        return id;
    }

    private static string WriteFeed(
        string root,
        string name,
        params GamePack[] packs) =>
        WriteFeed(root, name, packs, new FakeAdmission());

    private static string WriteFeed(
        string root,
        string name,
        GamePack pack,
        FakeAdmission admission) =>
        WriteFeed(root, name, [pack], admission);

    private static string WriteFeed(
        string root,
        string name,
        IReadOnlyList<GamePack> packs,
        FakeAdmission? admission = null)
    {
        _ = admission;
        var directory = Path.Combine(root, name);
        Directory.CreateDirectory(directory);
        var entries = new List<object>();
        foreach (var pack in packs)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(pack, GamePackJson.Options);
            var file = $"{pack.Id}.json";
            File.WriteAllBytes(Path.Combine(directory, file), bytes);
            entries.Add(new
            {
                id = pack.Id,
                version = pack.Version,
                sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)),
                file,
            });
        }
        File.WriteAllBytes(
            Path.Combine(directory, "index.json"),
            JsonSerializer.SerializeToUtf8Bytes(new { schema = 1, packs = entries }));
        File.WriteAllText(Path.Combine(directory, "index.sig"), "signed");
        return directory;
    }

    private sealed class FakeAdmission : IPackAdmission
    {
        public string? SignatureError { get; init; }

        public string? VerifyDocument(byte[] document, string? signatureBase64) =>
            SignatureError;

        public string? RevocationReason(string id, string version, string sha256) => null;
    }

    private sealed class TempRoot : IDisposable
    {
        internal string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "recipes-feed-" + Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            if (Directory.Exists(Path))
                Directory.Delete(Path, recursive: true);
        }
    }
}

using FluentAssertions;
using Re.Application;
using Re.GameFamilies.Recipes;
using Re.Module.Loaders;
using Re.Platform.Local;
using Re.Product;
using Re.Product.Sharing;
using Re.Sharing;
using Re.Testing;

namespace Re.Module.Recipes.Tests;

public sealed class RecipeShareSyncTests
{
    [Fact]
    public async Task RealRecipeProfileAutoApplyPreservesOneExtraAndStopsOnManagedConflicts()
    {
        using var root = new TempRoot();
        using var http = new HttpClient();
        var feed = Path.Combine(root.Path, "feed");
        Directory.CreateDirectory(feed);

        var owner = new Machine(Path.Combine(root.Path, "owner"), new FakeThunderstoreClient()
            .Add("Author", "Managed", "1.0.0",
                RecipeTestRuntime.Archive(("plugins/managed.dll", "one"))));
        await owner.Packages.ApplyExactAsync(
            owner.Pack,
            "shared",
            [new RecipePackagePin("Author", "Managed", "1.0.0", true)],
            replace: true,
            CancellationToken.None);
        var ownerConfig = Path.Combine(
            owner.Runtime.InspectContext(owner.Pack).Layout.ProfileRoot("shared"),
            "BepInEx", "config", "shared.cfg");
        Directory.CreateDirectory(Path.GetDirectoryName(ownerConfig)!);
        File.WriteAllText(ownerConfig, "v1");

        var ownerManager = new ShareManager(
            Registry(owner.Share),
            new InMemoryStore(),
            Path.Combine(root.Path, "owner", "share"),
            http);
        var ownerCreated = await ownerManager.CreateAsync(
            owner.Pack.EcosystemId,
            $"{owner.Pack.Id}/shared",
            "Coop",
            null,
            null,
            includeUserFiles: true);
        await ownerManager.PublishAsync(ownerCreated.Id, feed);

        var optIn = new Machine(Path.Combine(root.Path, "follower-a"), new FakeThunderstoreClient()
            .Add("Author", "Managed", "1.0.0",
                RecipeTestRuntime.Archive(("plugins/managed.dll", "one")))
            .Add("Extra", "Ultrawide", "1.0.0",
                RecipeTestRuntime.Archive(("plugins/uw.dll", "ultra"))));
        var optInImported = await optIn.Manager.ImportAsync(
            feed,
            new ShareImportOptions(
                AllowWrite: true,
                Sources: ShareSourceConsent.All,
                Follow: true,
                AllowUserData: true));
        optInImported.Record.LocalTarget.Should().Be($"{optIn.Pack.Id}/shared");

        var target = (await optIn.Targets.ListAsync(optIn.Pack.EcosystemId))
            .Single(item => item.Id == optInImported.Record.LocalTarget);
        target.Rules.AllowsAutoApply.Should().BeTrue();
        target.Capabilities.Should().Contain(GameTargetCapabilities.Share);
        target.Capabilities.Should().Contain(GameTargetCapabilities.Backup);
        target.CheckpointSets.Should().Contain(ContentInstanceIds.Single);
        var listed = await optIn.Manager.ListTargetsAsync();
        var sharedTarget = listed.Targets.Single(
            item => item.Id == optInImported.Record.LocalTarget);
        sharedTarget.Rules.AllowsAutoApply.Should().BeTrue();
        sharedTarget.HasCapability(GameTargetCapabilities.Share).Should().BeTrue();

        await optIn.SetAfterImport(optInImported.Record.Id);

        await optIn.Packages.ApplyExactAsync(
            optIn.Pack,
            "shared",
            [new RecipePackagePin("Extra", "Ultrawide", "1.0.0", true)],
            replace: false,
            CancellationToken.None);
        var extraPackage = optIn.Runtime.InspectContext(optIn.Pack)
            .Profiles.Read("shared").Packages
            .Single(package => package.Key == "Extra/Ultrawide");
        var extraFile = extraPackage.Files.Should().ContainSingle().Subject;
        var extraPath = Path.Combine(
            optIn.Runtime.InspectContext(optIn.Pack).Layout.ProfileRoot("shared"),
            extraFile.Path);

        var optOut = new Machine(Path.Combine(root.Path, "follower-b"), new FakeThunderstoreClient()
            .Add("Author", "Managed", "1.0.0",
                RecipeTestRuntime.Archive(("plugins/managed.dll", "one")))
            .Add("Extra", "Ultrawide", "1.0.0",
                RecipeTestRuntime.Archive(("plugins/uw.dll", "ultra"))));
        var optOutImported = await optOut.Manager.ImportAsync(
            feed,
            new ShareImportOptions(
                AllowWrite: true,
                Sources: ShareSourceConsent.All,
                Follow: true,
                AllowUserData: true));
        optOutImported.Record.PreserveLocalAdditions.Should().BeFalse();
        await optOut.Packages.ApplyExactAsync(
            optOut.Pack,
            "shared",
            [new RecipePackagePin("Extra", "Ultrawide", "1.0.0", true)],
            replace: false,
            CancellationToken.None);

        File.WriteAllText(ownerConfig, "v2");
        await ownerManager.RefreshAsync(ownerCreated.Id);
        await ownerManager.PublishAsync(ownerCreated.Id, feed);

        var automatic = await optIn.Manager.SyncAsync(autoApplyOnly: true);
        automatic.Items.Should().ContainSingle()
            .Which.Status.Should().Be(ShareStatuses.Updated);
        var updated = await optIn.Manager.RequireAsync(optInImported.Record.Id);
        updated.Document.Revision.Should().Be(2);
        updated.PreserveLocalAdditions.Should().BeTrue();
        updated.History.Last().CheckpointId.Should().NotBeNullOrEmpty();
        var checkpoints = await optIn.Checkpoints.ListAsync(
            optIn.Pack.EcosystemId, updated.LocalTarget);
        checkpoints.Should().ContainSingle();

        var optInDocument = optIn.Runtime.InspectContext(optIn.Pack).Profiles.Read("shared");
        optInDocument.Packages.Select(package => package.Key)
            .Should().BeEquivalentTo(new[] { "Author/Managed", "Extra/Ultrawide" });
        File.ReadAllText(extraPath).Should().Be("ultra");
        File.ReadAllText(Path.Combine(
                optIn.Runtime.InspectContext(optIn.Pack).Layout.ProfileRoot("shared"),
                "BepInEx", "config", "shared.cfg"))
            .Should().Be("v2");

        var optOutBlocked = await optOut.Manager.SyncAsync();
        optOutBlocked.Items.Should().ContainSingle()
            .Which.Status.Should().Be(ShareStatuses.LocalChanges);
        (await optOut.Manager.RequireAsync(optOutImported.Record.Id))
            .Document.Revision.Should().Be(1);
        File.ReadAllText(Path.Combine(
                optOut.Runtime.InspectContext(optOut.Pack).Layout.ProfileRoot("shared"),
                "BepInEx", "config", "shared.cfg"))
            .Should().Be("v1");

        var optInConfig = Path.Combine(
            optIn.Runtime.InspectContext(optIn.Pack).Layout.ProfileRoot("shared"),
            "BepInEx", "config", "shared.cfg");
        File.WriteAllText(optInConfig, "locally-edited");
        File.WriteAllText(ownerConfig, "v3");
        await ownerManager.RefreshAsync(ownerCreated.Id);
        await ownerManager.PublishAsync(ownerCreated.Id, feed);

        var conflict = await optIn.Manager.SyncAsync(force: true);
        conflict.Items.Should().ContainSingle()
            .Which.Status.Should().Be(ShareStatuses.PreserveConflict);
        (await optIn.Manager.RequireAsync(optInImported.Record.Id))
            .Document.Revision.Should().Be(2);
        File.ReadAllText(optInConfig).Should().Be("locally-edited");
        File.ReadAllText(extraPath).Should().Be("ultra");

        File.WriteAllText(optInConfig, "v2");
        var managedFile = optInDocument.Packages
            .Single(package => package.Key == "Author/Managed")
            .Files.Should().ContainSingle().Subject;
        var managedPath = Path.Combine(
            optIn.Runtime.InspectContext(optIn.Pack).Layout.ProfileRoot("shared"),
            managedFile.Path);
        File.Delete(managedPath);

        var deletedManaged = await optIn.Manager.SyncAsync(force: true);
        deletedManaged.Items.Should().ContainSingle()
            .Which.Status.Should().Be(ShareStatuses.PreserveConflict);
        File.Exists(managedPath).Should().BeFalse();
        File.ReadAllText(optInConfig).Should().Be("v2");
        (await optIn.Manager.RequireAsync(optInImported.Record.Id))
            .Document.Revision.Should().Be(2);
        File.ReadAllText(extraPath).Should().Be("ultra");
    }

    [Fact]
    public async Task PreservePreviewMarksLocalExtrasAndConfigUserDataNeed()
    {
        using var root = new TempRoot();
        using var http = new HttpClient();
        var feed = Path.Combine(root.Path, "feed");
        Directory.CreateDirectory(feed);

        var owner = new Machine(Path.Combine(root.Path, "owner"), new FakeThunderstoreClient()
            .Add("Author", "Managed", "1.0.0",
                RecipeTestRuntime.Archive(("plugins/managed.dll", "one"))));
        await owner.Packages.ApplyExactAsync(
            owner.Pack,
            "shared",
            [new RecipePackagePin("Author", "Managed", "1.0.0", true)],
            replace: true,
            CancellationToken.None);
        var ownerConfig = Path.Combine(
            owner.Runtime.InspectContext(owner.Pack).Layout.ProfileRoot("shared"),
            "BepInEx", "config", "shared.cfg");
        Directory.CreateDirectory(Path.GetDirectoryName(ownerConfig)!);
        File.WriteAllText(ownerConfig, "v1");
        var ownerManager = new ShareManager(
            Registry(owner.Share),
            new InMemoryStore(),
            Path.Combine(root.Path, "owner", "share"),
            http);
        var ownerCreated = await ownerManager.CreateAsync(
            owner.Pack.EcosystemId,
            $"{owner.Pack.Id}/shared",
            "Coop",
            null,
            null,
            includeUserFiles: true);
        await ownerManager.PublishAsync(ownerCreated.Id, feed);

        var follower = new Machine(Path.Combine(root.Path, "follower"), new FakeThunderstoreClient()
            .Add("Author", "Managed", "1.0.0",
                RecipeTestRuntime.Archive(("plugins/managed.dll", "one")))
            .Add("Extra", "Ultrawide", "1.0.0",
                RecipeTestRuntime.Archive(("plugins/uw.dll", "ultra"))));
        var imported = await follower.Manager.ImportAsync(
            feed,
            new ShareImportOptions(
                AllowWrite: true,
                Sources: ShareSourceConsent.All,
                Follow: true,
                AllowUserData: true));
        await follower.Packages.ApplyExactAsync(
            follower.Pack,
            "shared",
            [new RecipePackagePin("Extra", "Ultrawide", "1.0.0", true)],
            replace: false,
            CancellationToken.None);

        File.WriteAllText(ownerConfig, "v2");
        await ownerManager.RefreshAsync(ownerCreated.Id);
        await ownerManager.PublishAsync(ownerCreated.Id, feed);

        var preservePreview = await follower.Manager.PreviewAsync(
            feed,
            new SharePreviewOptions { PreserveLocalAdditions = true });
        preservePreview.Preview.CanApply.Should().BeTrue();
        preservePreview.Preview.PreserveLocalAdditionsSupported.Should().BeTrue();
        preservePreview.Preview.RequiresUserData.Should().BeTrue();
        preservePreview.Preview.Files.Should().ContainSingle(row =>
            row.Id == "Extra/Ultrawide" && row.Change == ShareFileChanges.Preserve);
        preservePreview.Preview.Files.Should().Contain(row =>
            row.Id == "Author/Managed" && row.Change == ShareFileChanges.Keep);

        var plainPreview = await follower.Manager.PreviewAsync(
            feed,
            new SharePreviewOptions { PreserveLocalAdditions = false });
        plainPreview.PlanId.Should().NotBe(preservePreview.PlanId);

        await follower.Manager.SetPreserveLocalAdditionsAsync(imported.Record.Id, true);
        File.WriteAllText(
            Path.Combine(
                follower.Runtime.InspectContext(follower.Pack).Layout.ProfileRoot("shared"),
                "BepInEx", "config", "shared.cfg"),
            "local-config-edit");
        var conflictPreview = await follower.Manager.PreviewAsync(
            feed,
            new SharePreviewOptions { PreserveLocalAdditions = true });
        conflictPreview.Preview.CanApply.Should().BeFalse();
        conflictPreview.Preview.RefusalCode.Should().Be(ShareCodes.PreserveConflict);
        conflictPreview.Preview.Conflicts.Should().Contain(conflict =>
            conflict.Contains("shared.cfg"));
    }

    private static ShareGameRegistry Registry(RecipeShareGame share)
    {
        var registry = new ShareGameRegistry();
        registry.Add(share);
        return registry;
    }

    private sealed class Machine
    {
        public Machine(string root, FakeThunderstoreClient client)
        {
            Root = root;
            Client = client;
            Runtime = RecipeTestRuntime.Create(root, new HttpClient());
            Pack = RecipeTestRuntime.Pack(Runtime);
            Packages = new RecipePackageService(
                Runtime, _ => RecipeTestProviders.Source(Client));
            Share = new RecipeShareGame(Runtime, Pack, Packages);
            GameStatuses = new GameStatusRegistry();
            GameStatuses.AddProvider(new RecipeGameStatusProvider(Runtime));
            Targets = new GameTargetRegistry(GameStatuses);
            Checkpoints = new GameTargetCheckpoints(
                Targets, GameStatuses, Path.Combine(root, "checkpoints"));
            Manager = new ShareManager(
                Registry(Share),
                new InMemoryStore(),
                Path.Combine(root, "share"),
                new HttpClient(),
                targets: Targets,
                checkpoints: Checkpoints);
        }

        public string Root { get; }

        public FakeThunderstoreClient Client { get; }

        public RecipeRuntime Runtime { get; }

        public GamePack Pack { get; }

        public RecipePackageService Packages { get; }

        public RecipeShareGame Share { get; }

        public GameStatusRegistry GameStatuses { get; }

        public GameTargetRegistry Targets { get; }

        public GameTargetCheckpoints Checkpoints { get; }

        public ShareManager Manager { get; }

        public async Task SetAfterImport(string profileId)
        {
            await Manager.SetPreserveLocalAdditionsAsync(profileId, true);
            await Manager.SetAutoApplyAsync(profileId, true);
            (await Manager.AutoApplyAvailableAsync(profileId)).Should().BeTrue();
            (await Manager.SupportsLocalAdditionsAsync(profileId)).Should().BeTrue();
        }
    }

    private sealed class TempRoot : IDisposable
    {
        public TempRoot()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "re-recipes-share-sync-tests",
                Guid.NewGuid().ToString("n"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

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

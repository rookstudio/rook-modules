using FluentAssertions;
using Re.GameFamilies.Thunderstore;
using Re.Module.Sdk;
using Re.Product;

namespace Re.Module.Recipes.Tests;

/// <summary>The platform forms of one recipe pack: the active profile, Thunderstore search and
/// exact closure, the consented apply/edit path, update check/apply, backup and Steam captures.
/// Every client is fake; no test reaches Thunderstore or Steam.</summary>
public sealed class RecipeContentTests
{
    [Fact]
    public async Task ThePlatformProfilePublishesStableThunderstoreEntryIds()
    {
        using var root = new TempRoot();
        using var http = new HttpClient();
        var client = new FakeThunderstoreClient().Add(
            "Author", "Mod", "1.0.0",
            RecipeTestRuntime.Archive(("plugins/mod.dll", "one")));
        var runtime = RecipeTestRuntime.Create(root.Path, http, _ => client);
        var pack = RecipeTestRuntime.Pack(runtime);
        var apply = await new RecipePackageService(runtime).ApplyExactAsync(
            pack,
            "shared",
            [new RecipePackagePin("Author", "Mod", "1.0.0", true)],
            replace: true,
            CancellationToken.None);
        apply.Succeeded.Should().BeTrue(apply.Detail);
        RecipeTestRuntime.Activate(runtime, pack, "shared");
        var game = new RecipeGameStatus(runtime, pack).Should().BeAssignableTo<IContentGame>().Subject;

        var profiles = await game.ListProfilesAsync();

        profiles.Should().ContainSingle();
        var profile = profiles[0];
        profile.InstanceId.Should().Be(ContentInstanceIds.Single);
        profile.DisplayName.Should().Contain("shared");
        profile.Entries.Should().ContainSingle();
        var entry = profile.Entries[0];
        entry.Id.Should().Be("thunderstore:Author/Mod");
        entry.Version.Should().Be("1.0.0");
        entry.Enabled.Should().BeTrue();
        entry.Source.Should().Be("thunderstore");
        profile.Edit.Enabled.Should().BeFalse("the CLI stamps IContentEdit.Edits on read");
        new RecipeGameStatus(runtime, pack).Edits.Enabled.Should().BeTrue();
        profile.Sources.Should().Contain(source => source.Kind == "thunderstore");
    }

    [Fact]
    public async Task SearchUsesTheThunderstoreProviderAndRejectsAnotherKind()
    {
        using var root = new TempRoot();
        using var http = new HttpClient();
        var client = new FakeThunderstoreClient().WithSearch(
            new ThunderstorePackageSummary(
                "Author", "Mod", "A mod", 12, null, false, null));
        var runtime = RecipeTestRuntime.Create(root.Path, http, _ => client);
        var pack = RecipeTestRuntime.Pack(runtime);
        var game = new RecipeGameStatus(runtime, pack).Should().BeAssignableTo<IContentGame>().Subject;

        var hits = await game.SearchAsync(new ContentQuery(
            InstanceId: ContentInstanceIds.Single,
            Query: "Mod")
        {
            Source = "thunderstore",
        });

        hits.Should().ContainSingle();
        hits[0].Id.Should().Be("thunderstore:Author/Mod");
        hits[0].Source.Should().Be("thunderstore");
        hits[0].Facts["downloads"].Should().Be("12");
        (await game.SearchAsync(new ContentQuery(
            InstanceId: ContentInstanceIds.Single,
            Query: "Mod",
            Kind: ContentKinds.Modpack))).Should().BeEmpty();
    }

    [Fact]
    public async Task ResolveAddsRequiredDependenciesAndRefusesALoaderMismatch()
    {
        using var root = new TempRoot();
        using var http = new HttpClient();
        var pack = RecipeTestRuntime.Pack(RecipeTestRuntime.Create(root.Path, http));
        var client = new FakeThunderstoreClient()
            .Add("Author", "Mod", "1.0.0",
                RecipeTestRuntime.Archive(("plugins/mod.dll", "one")), latest: false,
                dependencies: ["Dep-Other-1.0.0"])
            .Add("Dep", "Other", "1.0.0",
                RecipeTestRuntime.Archive(("plugins/other.dll", "dependency")));
        var runtime = RecipeTestRuntime.Create(root.Path, http, _ => client);
        var game = new RecipeGameStatus(runtime, pack).Should().BeAssignableTo<IContentGame>().Subject;

        var plan = await game.ResolveAsync(new ContentPlanRequest(
            ContentInstanceIds.Single,
            [new ContentSelection("thunderstore:Author/Mod", "1.0.0")],
            ContentVersionPolicies.Exact));

        plan.CanApply.Should().BeTrue();
        plan.Packages.Select(package => package.Id).Should().BeEquivalentTo(
            ["thunderstore:Author/Mod", "thunderstore:Dep/Other"]);
        plan.Next.Should().Contain("--game " + pack.EcosystemId);

        var bad = new FakeThunderstoreClient().Add(
            "Author", "Bad", "1.0.0",
            RecipeTestRuntime.Archive(("plugins/bad.dll", "bad")),
            dependencies: [$"{pack.Loader.Package.Owner}-{pack.Loader.Package.Name}-0.0.1"]);
        var badRuntime = RecipeTestRuntime.Create(root.Path, http, _ => bad);
        var badGame = new RecipeGameStatus(badRuntime, pack)
            .Should().BeAssignableTo<IContentGame>().Subject;
        var refused = await badGame.ResolveAsync(new ContentPlanRequest(
            ContentInstanceIds.Single,
            [new ContentSelection("thunderstore:Author/Bad", "1.0.0")],
            ContentVersionPolicies.Exact));

        refused.CanApply.Should().BeFalse();
        refused.Conflicts.Should().Contain(conflict => conflict.Kind == "incompatible");
    }

    [Fact]
    public async Task ResolveRefusesTwoExactVersionsOfTheSameDependency()
    {
        using var root = new TempRoot();
        using var http = new HttpClient();
        var client = new FakeThunderstoreClient()
            .Add("One", "First", "1.0.0",
                RecipeTestRuntime.Archive(("plugins/first.dll", "first")),
                dependencies: ["Dep-Other-1.0.0"])
            .Add("Two", "Second", "1.0.0",
                RecipeTestRuntime.Archive(("plugins/second.dll", "second")),
                dependencies: ["Dep-Other-2.0.0"])
            .Add("Dep", "Other", "1.0.0",
                RecipeTestRuntime.Archive(("plugins/other-one.dll", "one")), latest: false)
            .Add("Dep", "Other", "2.0.0",
                RecipeTestRuntime.Archive(("plugins/other-two.dll", "two")));
        var runtime = RecipeTestRuntime.Create(root.Path, http, _ => client);
        var pack = RecipeTestRuntime.Pack(runtime);
        var game = new RecipeGameStatus(runtime, pack).Should().BeAssignableTo<IContentGame>().Subject;

        var plan = await game.ResolveAsync(new ContentPlanRequest(
            ContentInstanceIds.Single,
            [
                new ContentSelection("thunderstore:One/First", "1.0.0"),
                new ContentSelection("thunderstore:Two/Second", "1.0.0"),
            ],
            ContentVersionPolicies.Exact));

        plan.CanApply.Should().BeFalse();
        plan.Conflicts.Should().Contain(conflict => conflict.Kind == "version");
    }

    [Fact]
    public async Task ApplyInstallsTheExactClosureAndEditTogglesIt()
    {
        using var root = new TempRoot();
        using var http = new HttpClient();
        var client = new FakeThunderstoreClient()
            .Add("Author", "Mod", "1.0.0",
                RecipeTestRuntime.Archive(("plugins/mod.dll", "one")), latest: false,
                dependencies: ["Dep-Other-1.0.0"])
            .Add("Dep", "Other", "1.0.0",
                RecipeTestRuntime.Archive(("plugins/other.dll", "dependency")));
        var runtime = RecipeTestRuntime.Create(root.Path, http, _ => client);
        var pack = RecipeTestRuntime.Pack(runtime);
        var status = new RecipeGameStatus(runtime, pack);
        var apply = status.Should().BeAssignableTo<IContentApply>().Subject;

        var applied = await apply.ApplyAsync(new ContentApplyRequest(
            ContentInstanceIds.Single,
            [new ContentSelection("thunderstore:Author/Mod", "1.0.0")],
            ContentVersionPolicies.Exact,
            AllowDownload: true,
            Confirmed: true), null);

        applied.Applied.Should().BeTrue();
        applied.Packages.Select(package => package.Id).Should().BeEquivalentTo(
            ["thunderstore:Author/Mod", "thunderstore:Dep/Other"]);
        var context = runtime.InspectContext(pack);
        File.Exists(Path.Combine(
            context.Layout.ProfileRoot("default"),
            "BepInEx/plugins/Author-Mod/mod.dll")).Should().BeTrue();

        var edit = status.Should().BeAssignableTo<IContentEdit>().Subject;
        var profile = await edit.SetEnabledAsync(new ContentToggleRequest(
            ContentInstanceIds.Single,
            ["thunderstore:Author/Mod"],
            Enabled: false,
            Confirmed: true));

        profile.Entries.Single(entry => entry.Id == "thunderstore:Author/Mod")
            .Enabled.Should().BeFalse();
    }

    [Fact]
    public async Task UpdateCheckAndApplyInstallANewTransitiveDependency()
    {
        using var root = new TempRoot();
        using var http = new HttpClient();
        var client = new FakeThunderstoreClient()
            .Add("Author", "Mod", "1.0.0",
                RecipeTestRuntime.Archive(("plugins/mod.dll", "one")), latest: false)
            .Add("Author", "Mod", "1.1.0",
                RecipeTestRuntime.Archive(("plugins/mod.dll", "two")), latest: false,
                dependencies: ["Dep-Other-1.0.0"])
            .Add("Dep", "Other", "1.0.0",
                RecipeTestRuntime.Archive(("plugins/other.dll", "dependency")));
        var runtime = RecipeTestRuntime.Create(root.Path, http, _ => client);
        var pack = RecipeTestRuntime.Pack(runtime);
        var service = new RecipePackageService(runtime);
        (await service.ApplyExactAsync(
            pack,
            "shared",
            [new RecipePackagePin("Author", "Mod", "1.0.0", true)],
            replace: true,
            CancellationToken.None)).Succeeded.Should().BeTrue();
        RecipeTestRuntime.Activate(runtime, pack, "shared");
        var status = new RecipeGameStatus(runtime, pack);
        var update = status.Should().BeAssignableTo<IContentUpdate>().Subject;

        var check = await update.CheckAsync(ContentInstanceIds.Single);

        check.Available.Should().BeTrue();
        check.Changes.Should().Contain(change => change.Contains("1.0.0 -> 1.1.0"));
        var result = await update.ApplyAsync(new ContentUpdateApplyRequest(
            pack.EcosystemId, ContentInstanceIds.Single, Confirmed: true), null);

        result.Updated.Should().BeTrue();
        result.Applied.Should().Be(2);
        var document = runtime.InspectContext(pack).Profiles.Read("shared");
        document.Packages.Select(package => package.Key).Should().BeEquivalentTo(
            ["Author/Mod", "Dep/Other"]);
        document.Packages.Single(package => package.Key == "Author/Mod").Version
            .Should().Be("1.1.0");
    }

    [Fact]
    public async Task BackupDescribesTheLocalLayoutAndRestoresItAsBundledData()
    {
        using var root = new TempRoot();
        using var http = new HttpClient();
        var client = new FakeThunderstoreClient().Add(
            "Author", "Mod", "1.0.0",
            RecipeTestRuntime.Archive(("plugins/mod.dll", "one")));
        var runtime = RecipeTestRuntime.Create(root.Path, http, _ => client);
        var pack = RecipeTestRuntime.Pack(runtime);
        (await new RecipePackageService(runtime).ApplyExactAsync(
            pack,
            "shared",
            [new RecipePackagePin("Author", "Mod", "1.0.0", true)],
            replace: true,
            CancellationToken.None)).Succeeded.Should().BeTrue();
        var backup = new RecipeGameStatus(runtime, pack)
            .Should().BeAssignableTo<IBackupGame>().Subject;

        var sets = await backup.DescribeBackupAsync();

        sets.Should().ContainSingle();
        sets[0].Id.Should().Be(ContentInstanceIds.Single);
        sets[0].Root.Should().Be(runtime.LayoutRoot(pack));
        sets[0].Items.Should().ContainSingle()
            .Which.Class.Should().Be(BackupContentClass.LocalContent);
        var restored = await backup.RestoreAsync(new BackupRestoreContext(
            pack.EcosystemId,
            [new BackupRestoreSet(
                sets[0].Id,
                sets[0].Root,
                sets[0].RestoreHint,
                [new BackupRestoreItem(
                    Path.Combine(sets[0].Root, "profile.json"),
                    BackupContentClass.LocalContent,
                    Bundled: true,
                    Reason: null,
                    Remote: null)])],
            AllowNetwork: false));
        restored.Failures.Should().BeEmpty();
        restored.Restored.Should().Be(1);
        restored.Fetched.Should().Be(0);
    }

    [Fact]
    public void CaptureRootsFollowSteamsScreenshotLayout()
    {
        using var root = new TempRoot();
        var screenshots = Path.Combine(
            root.Path, "userdata", "123", "760", "remote", "1234", "screenshots");
        Directory.CreateDirectory(screenshots);
        File.WriteAllText(Path.Combine(screenshots, "shot.png"), "png");

        var roots = RecipeContent.RootsFor(root.Path, 1234);

        roots.Should().ContainSingle();
        roots[0].Id.Should().Be("screenshots");
        roots[0].InstanceId.Should().Be(ContentInstanceIds.Single);
        roots[0].Path.Should().Be(screenshots);
        roots[0].MediaKind.Should().Be(CaptureMediaKinds.Image);
        RecipeContent.RootsFor(root.Path, 9999).Should().BeEmpty();
    }

    [Fact]
    public async Task CaptureRejectsAnUnknownInstanceBeforeReadingSteam()
    {
        using var root = new TempRoot();
        using var http = new HttpClient();
        var runtime = RecipeTestRuntime.Create(root.Path, http);
        var pack = RecipeTestRuntime.Pack(runtime);
        var captures = new RecipeGameStatus(runtime, pack)
            .Should().BeAssignableTo<ICaptureSource>().Subject;

        var act = () => captures.ListRootsAsync(new CaptureSourceRequest("other"));

        await act.Should().ThrowAsync<CaptureException>()
            .Where(exception => exception.Code == CaptureErrorCodes.NoSource);
    }

    private sealed class TempRoot : IDisposable
    {
        internal string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "recipes-content-" + Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            if (Directory.Exists(Path))
                Directory.Delete(Path, recursive: true);
        }
    }
}

using System.Globalization;
using FluentAssertions;
using Re.GameFamilies.Thunderstore;
using Re.Module.Loaders;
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
        profile.InstanceId.Should().Be($"{pack.Id}/shared");
        profile.IsActive.Should().BeTrue();
        profile.DisplayName.Should().Contain("shared");
        profile.Policy.Install.Should().Be(ContentVersionPolicies.Latest);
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
        plan.Next.Should().Contain("--instance " + ContentInstanceIds.Single);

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
        check.InstanceId.Should().Be(ContentInstanceIds.Single);
        check.Changes.Should().Contain(change => change.Contains("1.0.0 -> 1.1.0"));
        var result = await update.ApplyAsync(new ContentUpdateApplyRequest(
            pack.EcosystemId, ContentInstanceIds.Single, Confirmed: true), null);

        result.Updated.Should().BeTrue();
        result.InstanceId.Should().Be(ContentInstanceIds.Single);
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

    [Fact]
    public async Task ListProfilesPublishesEveryNamedProfileWithCanonicalInstanceIds()
    {
        using var root = new TempRoot();
        using var http = new HttpClient();
        var client = new FakeThunderstoreClient()
            .Add("Author", "Alpha", "1.0.0",
                RecipeTestRuntime.Archive(("plugins/alpha.dll", "alpha")))
            .Add("Author", "Beta", "1.0.0",
                RecipeTestRuntime.Archive(("plugins/beta.dll", "beta")));
        var runtime = RecipeTestRuntime.Create(root.Path, http, _ => client);
        var pack = RecipeTestRuntime.Pack(runtime);
        var service = new RecipePackageService(runtime);
        (await service.ApplyExactAsync(
            pack,
            "alpha",
            [new RecipePackagePin("Author", "Alpha", "1.0.0", true)],
            replace: true,
            CancellationToken.None)).Succeeded.Should().BeTrue();
        (await service.ApplyExactAsync(
            pack,
            "beta",
            [new RecipePackagePin("Author", "Beta", "1.0.0", true)],
            replace: true,
            CancellationToken.None)).Succeeded.Should().BeTrue();
        RecipeTestRuntime.Activate(runtime, pack, "alpha");
        var game = new RecipeGameStatus(runtime, pack).Should().BeAssignableTo<IContentGame>().Subject;

        var profiles = await game.ListProfilesAsync();

        profiles.Should().HaveCount(2);
        var alpha = profiles.Single(profile => profile.InstanceId == $"{pack.Id}/alpha");
        alpha.IsActive.Should().BeTrue();
        alpha.Entries.Should().ContainSingle()
            .Which.Id.Should().Be("thunderstore:Author/Alpha");
        var beta = profiles.Single(profile => profile.InstanceId == $"{pack.Id}/beta");
        beta.IsActive.Should().BeFalse();
        beta.Entries.Should().ContainSingle()
            .Which.Id.Should().Be("thunderstore:Author/Beta");
    }

    [Fact]
    public async Task ListProfilesKeepsReadableProfilesWhenOneProfileIsUnreadable()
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
            "good",
            [new RecipePackagePin("Author", "Mod", "1.0.0", true)],
            replace: true,
            CancellationToken.None)).Succeeded.Should().BeTrue();
        var layout = runtime.InspectContext(pack).Layout;
        Directory.CreateDirectory(layout.ProfileRoot("broken"));
        File.WriteAllText(layout.ProfileFile("broken"), "{ not json");
        var game = new RecipeGameStatus(runtime, pack).Should().BeAssignableTo<IContentGame>().Subject;

        var profiles = await game.ListProfilesAsync();

        profiles.Should().HaveCount(2);
        var good = profiles.Single(profile => profile.InstanceId == $"{pack.Id}/good");
        good.Warnings.Should().BeEmpty();
        good.Entries.Should().ContainSingle();
        var broken = profiles.Single(profile => profile.InstanceId == $"{pack.Id}/broken");
        broken.Entries.Should().BeEmpty();
        broken.Warnings.Should().Contain(warning => warning.Contains("could not be read"));
    }

    [Fact]
    public async Task ListProfilesPreservesTheFallbackWhenNoProfileExists()
    {
        using var root = new TempRoot();
        using var http = new HttpClient();
        var runtime = RecipeTestRuntime.Create(root.Path, http);
        var pack = RecipeTestRuntime.Pack(runtime);
        var game = new RecipeGameStatus(runtime, pack).Should().BeAssignableTo<IContentGame>().Subject;

        var profiles = await game.ListProfilesAsync();

        profiles.Should().ContainSingle();
        profiles[0].InstanceId.Should().Be(ContentInstanceIds.Single);
        profiles[0].Entries.Should().BeEmpty();
        profiles[0].Warnings.Should().NotBeEmpty();
    }

    [Fact]
    public async Task ResolveNamesTheRequestedProfileAndRefusesUnknownInstances()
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
            "other",
            [new RecipePackagePin("Author", "Mod", "1.0.0", true)],
            replace: true,
            CancellationToken.None)).Succeeded.Should().BeTrue();
        var game = new RecipeGameStatus(runtime, pack).Should().BeAssignableTo<IContentGame>().Subject;

        var target = await game.ResolveAsync(new ContentPlanRequest(
            $"{pack.Id}/other",
            [new ContentSelection("thunderstore:Author/Mod", "1.0.0")],
            ContentVersionPolicies.Exact));

        target.CanApply.Should().BeTrue();
        target.Next.Should().Contain($"--instance {pack.Id}/other");

        var wrongPack = () => game.ResolveAsync(new ContentPlanRequest(
            "other-pack/other",
            [new ContentSelection("thunderstore:Author/Mod", "1.0.0")],
            ContentVersionPolicies.Exact));
        await wrongPack.Should().ThrowAsync<ContentCapabilityException>()
            .Where(exception => exception.Code == ContentErrorCodes.NoInstance);
        var missing = () => game.ResolveAsync(new ContentPlanRequest(
            $"{pack.Id}/missing",
            [new ContentSelection("thunderstore:Author/Mod", "1.0.0")],
            ContentVersionPolicies.Exact));
        await missing.Should().ThrowAsync<ContentCapabilityException>()
            .Where(exception => exception.Code == ContentErrorCodes.NoInstance);
    }

    [Fact]
    public async Task InactiveProfileApplyEnableReorderAndSortLeaveTheActiveProfileUntouched()
    {
        using var root = new TempRoot();
        using var http = new HttpClient();
        var client = new FakeThunderstoreClient()
            .Add("Author", "Base", "1.0.0",
                RecipeTestRuntime.Archive(("plugins/base.dll", "base")))
            .Add("Author", "Top", "1.0.0",
                RecipeTestRuntime.Archive(("plugins/top.dll", "top")),
                dependencies: "Author/Base@1.0.0")
            .Add("Author", "Extra", "1.0.0",
                RecipeTestRuntime.Archive(("plugins/extra.dll", "extra")))
            .Add("Author", "New", "1.0.0",
                RecipeTestRuntime.Archive(("plugins/new.dll", "new")));
        var families = FirstPartyLoaderFamilies.CreateRegistry("recipes-tests");
        var bepinex = families.Find("bepinex5.loader")!;
        families.Remove("bepinex5.loader");
        families.Register(bepinex with { SupportsLoadOrder = true }, "recipes-tests");
        var runtime = RecipeTestRuntime.Create(
            root.Path,
            http,
            _ => client,
            families: families);
        var pack = RecipeTestRuntime.Pack(runtime);
        var service = new RecipePackageService(runtime);
        (await service.ApplyExactAsync(
            pack,
            "active",
            [new RecipePackagePin("Author", "Extra", "1.0.0", true)],
            replace: true,
            CancellationToken.None)).Succeeded.Should().BeTrue();
        (await service.ApplyExactAsync(
            pack,
            "other",
            [
                new RecipePackagePin("Author", "Base", "1.0.0", true),
                new RecipePackagePin("Author", "Top", "1.0.0", true),
            ],
            replace: true,
            CancellationToken.None)).Succeeded.Should().BeTrue();
        RecipeTestRuntime.Activate(runtime, pack, "active");
        var status = new RecipeGameStatus(runtime, pack);
        var apply = status.Should().BeAssignableTo<IContentApply>().Subject;
        var edit = status.Should().BeAssignableTo<IContentEdit>().Subject;

        var applied = await apply.ApplyAsync(new ContentApplyRequest(
            $"{pack.Id}/other",
            [new ContentSelection("thunderstore:Author/New", "1.0.0")],
            ContentVersionPolicies.Exact,
            AllowDownload: true,
            Confirmed: true), null);

        applied.Applied.Should().BeTrue();
        var profiles = runtime.InspectContext(pack).Profiles;
        profiles.Read("other").Packages.Select(package => package.Key).Should().BeEquivalentTo(
            ["Author/Base", "Author/Top", "Author/New"]);
        profiles.Read("active").Packages.Select(package => package.Key).Should().Equal("Author/Extra");
        profiles.ActiveName.Should().Be("active");

        var toggled = await edit.SetEnabledAsync(new ContentToggleRequest(
            $"{pack.Id}/other",
            ["thunderstore:Author/Top"],
            Enabled: false,
            Confirmed: true));

        toggled.InstanceId.Should().Be($"{pack.Id}/other");
        toggled.Entries.Single(entry => entry.Id == "thunderstore:Author/Top")
            .Enabled.Should().BeFalse();
        profiles.Read("active").Packages.Single().Enabled.Should().BeTrue();
        profiles.Read("active").Packages.Select(package => package.Key).Should().Equal("Author/Extra");

        var reordered = await edit.ReorderAsync(new ContentOrderRequest(
            $"{pack.Id}/other",
            ["thunderstore:Author/New", "thunderstore:Author/Base"],
            Confirmed: true));

        reordered.InstanceId.Should().Be($"{pack.Id}/other");
        profiles.Read("other").LoadOrder.Should().Equal("Author/New", "Author/Base");
        profiles.Read("active").LoadOrder.Should().BeEmpty();

        await edit.SetEnabledAsync(new ContentToggleRequest(
            $"{pack.Id}/other",
            ["thunderstore:Author/Top"],
            Enabled: true,
            Confirmed: true));
        await edit.ReorderAsync(new ContentOrderRequest(
            $"{pack.Id}/other",
            [
                "thunderstore:Author/Top",
                "thunderstore:Author/Base",
                "thunderstore:Author/New",
            ],
            Confirmed: true));
        profiles.Read("other").LoadOrder.Should().Equal("Author/Top", "Author/Base", "Author/New");

        var sorted = await edit.SortAsync(new ContentSortRequest(
            $"{pack.Id}/other",
            Confirmed: true));

        sorted.InstanceId.Should().Be($"{pack.Id}/other");
        profiles.Read("other").LoadOrder.Should().Equal("Author/Base", "Author/Top", "Author/New");
        profiles.Read("active").LoadOrder.Should().BeEmpty();
        profiles.Read("active").Packages.Select(package => package.Key).Should().Equal("Author/Extra");
        profiles.ActiveName.Should().Be("active");
    }

    [Fact]
    public async Task UpdateOfInactiveProfileLeavesActiveUntouchedAndInstallAliasResolvesActive()
    {
        using var root = new TempRoot();
        using var http = new HttpClient();
        var client = new FakeThunderstoreClient()
            .Add("Author", "Active", "1.0.0",
                RecipeTestRuntime.Archive(("plugins/active.dll", "active-one")),
                latest: false)
            .Add("Author", "Active", "1.1.0",
                RecipeTestRuntime.Archive(("plugins/active.dll", "active-two")))
            .Add("Author", "Other", "1.0.0",
                RecipeTestRuntime.Archive(("plugins/other.dll", "other-one")),
                latest: false)
            .Add("Author", "Other", "1.1.0",
                RecipeTestRuntime.Archive(("plugins/other.dll", "other-two")));
        var runtime = RecipeTestRuntime.Create(root.Path, http, _ => client);
        var pack = RecipeTestRuntime.Pack(runtime);
        var service = new RecipePackageService(runtime);
        (await service.ApplyExactAsync(
            pack,
            "active",
            [new RecipePackagePin("Author", "Active", "1.0.0", true)],
            replace: true,
            CancellationToken.None)).Succeeded.Should().BeTrue();
        (await service.ApplyExactAsync(
            pack,
            "other",
            [new RecipePackagePin("Author", "Other", "1.0.0", true)],
            replace: true,
            CancellationToken.None)).Succeeded.Should().BeTrue();
        RecipeTestRuntime.Activate(runtime, pack, "active");
        var update = new RecipeGameStatus(runtime, pack)
            .Should().BeAssignableTo<IContentUpdate>().Subject;

        var otherCheck = await update.CheckAsync($"{pack.Id}/other");

        otherCheck.Available.Should().BeTrue();
        otherCheck.InstanceId.Should().Be($"{pack.Id}/other");
        var otherApplied = await update.ApplyAsync(new ContentUpdateApplyRequest(
            pack.EcosystemId, $"{pack.Id}/other", Confirmed: true), null);

        otherApplied.Updated.Should().BeTrue();
        otherApplied.InstanceId.Should().Be($"{pack.Id}/other");
        var profiles = runtime.InspectContext(pack).Profiles;
        profiles.Read("other").Packages.Single().Version.Should().Be("1.1.0");
        profiles.Read("active").Packages.Single().Version.Should().Be("1.0.0");

        var aliasCheck = await update.CheckAsync(ContentInstanceIds.Single);

        aliasCheck.Available.Should().BeTrue();
        aliasCheck.InstanceId.Should().Be(ContentInstanceIds.Single);
        var aliasApplied = await update.ApplyAsync(new ContentUpdateApplyRequest(
            pack.EcosystemId, ContentInstanceIds.Single, Confirmed: true), null);

        aliasApplied.Updated.Should().BeTrue();
        aliasApplied.InstanceId.Should().Be(ContentInstanceIds.Single);
        profiles.Read("active").Packages.Single().Version.Should().Be("1.1.0");
        profiles.Read("other").Packages.Single().Version.Should().Be("1.1.0");
        profiles.ActiveName.Should().Be("active");

        await FluentActions.Awaiting(() => update.CheckAsync("other-pack/other"))
            .Should().ThrowAsync<ContentUpdateException>()
            .Where(exception => exception.Code == ContentUpdateErrorCodes.NoInstance);
        await FluentActions.Awaiting(() => update.CheckAsync($"{pack.Id}/missing"))
            .Should().ThrowAsync<ContentUpdateException>()
            .Where(exception => exception.Code == ContentUpdateErrorCodes.NoInstance);
        await FluentActions.Awaiting(() => update.ApplyAsync(
                new ContentUpdateApplyRequest(
                    pack.EcosystemId, $"{pack.Id}/missing", Confirmed: true), null))
            .Should().ThrowAsync<ContentUpdateException>()
            .Where(exception => exception.Code == ContentUpdateErrorCodes.NoInstance);
    }

    [Fact]
    public async Task CaptureAcceptsACanonicalProfileInstanceAndRefusesUnknownInstances()
    {
        using var root = new TempRoot();
        using var http = new HttpClient();
        var client = new FakeThunderstoreClient().Add(
            "Author", "Mod", "1.0.0",
            RecipeTestRuntime.Archive(("plugins/mod.dll", "one")));
        var steamRoot = Path.Combine(root.Path, "steam");
        var runtime = RecipeTestRuntime.Create(
            root.Path,
            http,
            _ => client,
            configuration: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["RL_STEAM_ROOT"] = steamRoot,
            });
        var pack = RecipeTestRuntime.Pack(runtime);
        var appId = RecipeRuntime.SteamAppId(pack)!.Value;
        Directory.CreateDirectory(Path.Combine(steamRoot, "steamapps"));
        Directory.CreateDirectory(Path.Combine(
            steamRoot,
            "userdata",
            "123",
            "760",
            "remote",
            appId.ToString(CultureInfo.InvariantCulture),
            "screenshots"));
        (await new RecipePackageService(runtime).ApplyExactAsync(
            pack,
            "shared",
            [new RecipePackagePin("Author", "Mod", "1.0.0", true)],
            replace: true,
            CancellationToken.None)).Succeeded.Should().BeTrue();
        var captures = new RecipeGameStatus(runtime, pack)
            .Should().BeAssignableTo<ICaptureSource>().Subject;

        var roots = await captures.ListRootsAsync(
            new CaptureSourceRequest($"{pack.Id}/shared"));
        roots.Should().OnlyContain(root => root.InstanceId == $"{pack.Id}/shared");
        await FluentActions.Awaiting(() => captures.ListRootsAsync(
                new CaptureSourceRequest("other-pack/shared")))
            .Should().ThrowAsync<CaptureException>()
            .Where(exception => exception.Code == CaptureErrorCodes.NoSource);
        await FluentActions.Awaiting(() => captures.ListRootsAsync(
                new CaptureSourceRequest($"{pack.Id}/missing")))
            .Should().ThrowAsync<CaptureException>()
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

using FluentAssertions;
using Re.GameFamilies.Loaders;
using Re.GameFamilies.Thunderstore;
using Re.Module.Loaders;
using Re.Module.Sdk;
using Re.Product;

namespace Re.Module.Recipes.Tests;

/// <summary>The platform forms of one recipe pack: the active profile, Thunderstore search and
/// exact closure, the consented apply/edit path, update check/apply, backup and store captures.
/// Every client is fake; no test reaches Thunderstore or a store client.</summary>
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
    public async Task CaptureRejectsAnUnknownInstanceBeforeReadingStore()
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
                "thunderstore:Author/Base",
                "thunderstore:Author/Top",
                "thunderstore:Author/New",
            ],
            Confirmed: true));
        profiles.Read("other").LoadOrder.Should().Equal("Author/Base", "Author/Top", "Author/New");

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
        var appId = pack.Game.Stores[0].AppId.Value;
        Directory.CreateDirectory(Path.Combine(steamRoot, "steamapps"));
        Directory.CreateDirectory(Path.Combine(
            steamRoot,
            "userdata",
            "123",
            "760",
            "remote",
            appId,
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

    [Fact]
    public async Task RepositoryBepInExProfileUsesRealDeploymentOrderAndValidatesReorders()
    {
        using var root = new TempRoot();
        using var http = new HttpClient();
        var client = new FakeThunderstoreClient()
            .Add("Zeta", "Base", "1.0.0",
                RecipeTestRuntime.Archive(("plugins/base.dll", "base")))
            .Add("Alpha", "Top", "1.0.0",
                RecipeTestRuntime.Archive(("plugins/top.dll", "top")),
                dependencies: "Zeta/Base@1.0.0")
            .Add("Mid", "Extra", "1.0.0",
                RecipeTestRuntime.Archive(("plugins/extra.dll", "extra")));
        var runtime = RecipeTestRuntime.Create(root.Path, http, _ => client);
        var pack = RecipeTestRuntime.Pack(runtime);
        var service = new RecipePackageService(runtime);
        (await service.ApplyExactAsync(
            pack,
            "shared",
            [
                new RecipePackagePin("Zeta", "Base", "1.0.0", true),
                new RecipePackagePin("Alpha", "Top", "1.0.0", true),
                new RecipePackagePin("Mid", "Extra", "1.0.0", true),
            ],
            replace: true,
            CancellationToken.None)).Succeeded.Should().BeTrue();
        RecipeTestRuntime.Activate(runtime, pack, "shared");
        var status = new RecipeGameStatus(runtime, pack);
        var content = status.Should().BeAssignableTo<IContentGame>().Subject;
        var edit = status.Should().BeAssignableTo<IContentEdit>().Subject;

        edit.Edits.Order.Should().BeTrue();
        edit.Edits.Sort.Should().BeTrue();
        var profile = (await content.ListProfilesAsync()).Should().ContainSingle().Subject;
        profile.OrderDescription.Should().NotBeNullOrWhiteSpace()
            .And.Contain("deployment")
            .And.Contain("BepInEx controls plugin startup");
        profile.Conflicts.Should().BeEmpty();
        profile.Entries.Single(entry => entry.Id == "thunderstore:Zeta/Base")
            .Order.Should().Be(0);
        profile.Entries.Single(entry => entry.Id == "thunderstore:Alpha/Top")
            .Order.Should().Be(1);
        profile.Entries.Single(entry => entry.Id == "thunderstore:Mid/Extra")
            .Order.Should().Be(2);
        profile.Entries.Single(entry => entry.Id == "thunderstore:Alpha/Top")
            .Dependencies.Should().Equal("thunderstore:Zeta/Base");

        var disabled = await edit.SetEnabledAsync(new ContentToggleRequest(
            $"{pack.Id}/shared",
            ["thunderstore:Mid/Extra"],
            Enabled: false,
            Confirmed: true));
        disabled.Entries.Single(entry => entry.Id == "thunderstore:Mid/Extra")
            .Order.Should().BeNull();
        disabled.Entries.Single(entry => entry.Id == "thunderstore:Zeta/Base")
            .Order.Should().Be(0);
        disabled.Entries.Single(entry => entry.Id == "thunderstore:Alpha/Top")
            .Order.Should().Be(1);
        disabled.Conflicts.Should().BeEmpty();

        var profiles = runtime.InspectContext(pack).Profiles;
        await FluentActions.Awaiting(() => edit.ReorderAsync(new ContentOrderRequest(
                $"{pack.Id}/shared",
                ["thunderstore:Alpha/Top", "thunderstore:Zeta/Base"],
                Confirmed: true)))
            .Should().ThrowAsync<ContentCapabilityException>()
            .Where(exception => exception.Code == ContentErrorCodes.InvalidPackage
                && exception.Message.Contains("must appear before"));
        await FluentActions.Awaiting(() => edit.ReorderAsync(new ContentOrderRequest(
                $"{pack.Id}/shared",
                ["thunderstore:Zeta/Base"],
                Confirmed: true)))
            .Should().ThrowAsync<ContentCapabilityException>()
            .Where(exception => exception.Code == ContentErrorCodes.InvalidPackage);
        await FluentActions.Awaiting(() => edit.ReorderAsync(new ContentOrderRequest(
                $"{pack.Id}/shared",
                ["thunderstore:Zeta/Base", "thunderstore:Zeta/Base"],
                Confirmed: true)))
            .Should().ThrowAsync<ContentCapabilityException>()
            .Where(exception => exception.Code == ContentErrorCodes.InvalidPackage);
        await FluentActions.Awaiting(() => edit.ReorderAsync(new ContentOrderRequest(
                $"{pack.Id}/shared",
                ["thunderstore:Zeta/Base", "thunderstore:Mid/Extra"],
                Confirmed: true)))
            .Should().ThrowAsync<ContentCapabilityException>()
            .Where(exception => exception.Code == ContentErrorCodes.InvalidPackage
                && exception.Message.Contains("disabled"));
        await FluentActions.Awaiting(() => edit.ReorderAsync(new ContentOrderRequest(
                $"{pack.Id}/shared",
                ["thunderstore:Zeta/Base@1.0.0", "thunderstore:Alpha/Top"],
                Confirmed: true)))
            .Should().ThrowAsync<ContentCapabilityException>()
            .Where(exception => exception.Code == ContentErrorCodes.InvalidPackage);
        profiles.Read("shared").LoadOrder.Should().Equal("Zeta/Base", "Alpha/Top");

        var reordered = await edit.ReorderAsync(new ContentOrderRequest(
            $"{pack.Id}/shared",
            ["thunderstore:Zeta/Base", "thunderstore:Alpha/Top"],
            Confirmed: true));
        reordered.Conflicts.Should().BeEmpty();

        var batchDisabled = await edit.SetEnabledAsync(new ContentToggleRequest(
            $"{pack.Id}/shared",
            ["thunderstore:Zeta/Base", "thunderstore:Alpha/Top"],
            Enabled: false,
            Confirmed: true));
        batchDisabled.Entries.Should().OnlyContain(entry =>
            !entry.Enabled && entry.Order == null);
        batchDisabled.Conflicts.Should().BeEmpty();
        profiles.Read("shared").LoadOrder.Should().BeEmpty();

        await edit.SetEnabledAsync(new ContentToggleRequest(
            $"{pack.Id}/shared",
            ["thunderstore:Alpha/Top"],
            Enabled: true,
            Confirmed: true));
        var partial = (await content.ListProfilesAsync()).Should().ContainSingle().Subject;
        partial.Conflicts.Should().ContainSingle(conflict =>
            conflict.PackageId == "thunderstore:Alpha/Top"
            && conflict.Kind == "missing"
            && conflict.Message.Contains("disabled"));
        partial.ConflictsFor("thunderstore:Alpha/Top").Should().ContainSingle();
        await FluentActions.Awaiting(() => edit.SortAsync(new ContentSortRequest(
                $"{pack.Id}/shared",
                Confirmed: true)))
            .Should().ThrowAsync<ContentCapabilityException>()
            .Where(exception => exception.Code == ContentErrorCodes.InvalidPackage);
        var forced = await edit.SortAsync(new ContentSortRequest(
            $"{pack.Id}/shared",
            Confirmed: true,
            Force: true));
        forced.Entries.Single(entry => entry.Id == "thunderstore:Alpha/Top")
            .Order.Should().Be(0);
        profiles.Read("shared").LoadOrder.Should().Equal("Alpha/Top");

        var restored = await edit.SetEnabledAsync(new ContentToggleRequest(
            $"{pack.Id}/shared",
            ["thunderstore:Zeta/Base"],
            Enabled: true,
            Confirmed: true));
        restored.Conflicts.Should().BeEmpty();
        restored.Entries.Single(entry => entry.Id == "thunderstore:Zeta/Base")
            .Order.Should().Be(0);
        restored.Entries.Single(entry => entry.Id == "thunderstore:Alpha/Top")
            .Order.Should().Be(1);
        profiles.Read("shared").LoadOrder.Should().Equal("Zeta/Base", "Alpha/Top");

        File.WriteAllText(runtime.InspectContext(pack).Layout.ActiveProfileFile, "ghost");
        await FluentActions.Awaiting(() => edit.ReorderAsync(new ContentOrderRequest(
                ContentInstanceIds.Single,
                ["thunderstore:Zeta/Base", "thunderstore:Alpha/Top"],
                Confirmed: true)))
            .Should().ThrowAsync<ContentCapabilityException>()
            .Where(exception => exception.Code == ContentErrorCodes.NoInstance);
    }

    [Fact]
    public async Task ProfileConflictsReportExactEntryIdsForMissingVersionsAndCycles()
    {
        using var root = new TempRoot();
        using var http = new HttpClient();
        var client = new FakeThunderstoreClient()
            .Add("Mod", "Base", "1.0.0",
                RecipeTestRuntime.Archive(("plugins/base-one.dll", "one")), latest: false)
            .Add("Mod", "Base", "2.0.0",
                RecipeTestRuntime.Archive(("plugins/base-two.dll", "two")))
            .Add("Mod", "Top", "1.0.0",
                RecipeTestRuntime.Archive(("plugins/top.dll", "top")),
                dependencies: "Mod/Base@1.0.0")
            .Add("Cyc", "A", "1.0.0",
                RecipeTestRuntime.Archive(("plugins/a.dll", "a")),
                dependencies: "Cyc/B")
            .Add("Cyc", "B", "1.0.0",
                RecipeTestRuntime.Archive(("plugins/b.dll", "b")),
                dependencies: "Cyc/A");
        var runtime = RecipeTestRuntime.Create(root.Path, http, _ => client);
        var pack = RecipeTestRuntime.Pack(runtime);
        var service = new RecipePackageService(runtime);
        (await service.ApplyExactAsync(
            pack,
            "version",
            [
                new RecipePackagePin("Mod", "Base", "1.0.0", true),
                new RecipePackagePin("Mod", "Top", "1.0.0", true),
            ],
            replace: true,
            CancellationToken.None)).Succeeded.Should().BeTrue();
        (await service.ApplyExactAsync(
            pack,
            "version",
            [new RecipePackagePin("Mod", "Base", "2.0.0", true)],
            replace: false,
            CancellationToken.None)).Succeeded.Should().BeTrue();
        (await service.ApplyExactAsync(
            pack,
            "cycle",
            [
                new RecipePackagePin("Cyc", "A", "1.0.0", true),
                new RecipePackagePin("Cyc", "B", "1.0.0", true),
            ],
            replace: true,
            CancellationToken.None)).Succeeded.Should().BeTrue();
        var context = runtime.InspectContext(pack);
        var store = context.Profiles.Should().BeAssignableTo<ContentProfiles>().Subject;
        store.Create("missing");
        store.Save(new ProfileDocument(
            [new InstalledPackage("Ghost", "Top", "1.0.0", ["Ghost/Absent@1.0.0"], true, [])])
        {
            Name = "missing",
        });
        RecipeTestRuntime.Activate(runtime, pack, "cycle");
        var status = new RecipeGameStatus(runtime, pack);
        var content = status.Should().BeAssignableTo<IContentGame>().Subject;
        var edit = status.Should().BeAssignableTo<IContentEdit>().Subject;

        var profiles = await content.ListProfilesAsync();
        var version = profiles.Single(profile => profile.InstanceId == $"{pack.Id}/version");
        version.Conflicts.Should().ContainSingle(conflict =>
            conflict.PackageId == "thunderstore:Mod/Top"
            && conflict.Kind == "incompatible"
            && conflict.Message.Contains("2.0.0"));
        version.ConflictsFor("thunderstore:Mod/Top").Should().ContainSingle();
        var cycle = profiles.Single(profile => profile.InstanceId == $"{pack.Id}/cycle");
        cycle.Conflicts.Select(conflict => conflict.PackageId).Should().BeEquivalentTo(
            ["thunderstore:Cyc/A", "thunderstore:Cyc/B"]);
        cycle.Conflicts.Should().OnlyContain(conflict => conflict.Kind == "cycle");
        var missing = profiles.Single(profile => profile.InstanceId == $"{pack.Id}/missing");
        missing.Conflicts.Should().ContainSingle(conflict =>
            conflict.PackageId == "thunderstore:Ghost/Top"
            && conflict.Kind == "missing"
            && conflict.Message.Contains("not installed"));

        await FluentActions.Awaiting(() => edit.SortAsync(new ContentSortRequest(
                $"{pack.Id}/cycle",
                Confirmed: true,
                Force: true)))
            .Should().ThrowAsync<ContentCapabilityException>()
            .Where(exception => exception.Code == ContentErrorCodes.InvalidPackage
                && exception.Message.Contains("cycle"));
        await FluentActions.Awaiting(() => edit.ReorderAsync(new ContentOrderRequest(
                $"{pack.Id}/cycle",
                ["thunderstore:Cyc/A", "thunderstore:Cyc/B"],
                Confirmed: true)))
            .Should().ThrowAsync<ContentCapabilityException>()
            .Where(exception => exception.Code == ContentErrorCodes.InvalidPackage
                && exception.Message.Contains("cycle"));

        store.SetLoadOrder("version", ["Mod/Top", "Mod/Base"]);
        var sorted = await edit.SortAsync(new ContentSortRequest(
            $"{pack.Id}/version",
            Confirmed: true,
            Force: true));
        sorted.Entries.Single(entry => entry.Id == "thunderstore:Mod/Base")
            .Order.Should().Be(0);
        sorted.Entries.Single(entry => entry.Id == "thunderstore:Mod/Top")
            .Order.Should().Be(1);
    }

    [Fact]
    public async Task MultiSelectionPlanAndApplyShareDependenciesAndPreserveOtherRoots()
    {
        using var root = new TempRoot();
        using var http = new HttpClient();
        var client = new FakeThunderstoreClient()
            .Add("Keep", "Other", "1.0.0",
                RecipeTestRuntime.Archive(("plugins/keep.dll", "keep")))
            .Add("One", "First", "1.0.0",
                RecipeTestRuntime.Archive(("plugins/first.dll", "first")),
                dependencies: "Shared-Dep-1.0.0")
            .Add("Two", "Second", "1.0.0",
                RecipeTestRuntime.Archive(("plugins/second.dll", "second")),
                dependencies: "Shared-Dep-1.0.0")
            .Add("Shared", "Dep", "1.0.0",
                RecipeTestRuntime.Archive(("plugins/shared.dll", "shared")));
        var runtime = RecipeTestRuntime.Create(root.Path, http, _ => client);
        var pack = RecipeTestRuntime.Pack(runtime);
        var service = new RecipePackageService(runtime);
        (await service.ApplyExactAsync(
            pack,
            "shared",
            [new RecipePackagePin("Keep", "Other", "1.0.0", true)],
            replace: true,
            CancellationToken.None)).Succeeded.Should().BeTrue();
        RecipeTestRuntime.Activate(runtime, pack, "shared");
        var status = new RecipeGameStatus(runtime, pack);
        var game = status.Should().BeAssignableTo<IContentGame>().Subject;
        var apply = status.Should().BeAssignableTo<IContentApply>().Subject;
        ContentSelection[] selections =
        [
            new("thunderstore:One/First", "1.0.0"),
            new("thunderstore:Two/Second", "1.0.0"),
        ];

        var plan = await game.ResolveAsync(new ContentPlanRequest(
            $"{pack.Id}/shared", selections, ContentVersionPolicies.Exact));

        plan.CanApply.Should().BeTrue();
        plan.Conflicts.Should().BeEmpty();
        plan.Packages.Select(package => package.Id).Should().BeEquivalentTo(
        [
            "thunderstore:One/First",
            "thunderstore:Two/Second",
            "thunderstore:Shared/Dep",
        ]);
        plan.Packages.Single(package => package.Id == "thunderstore:One/First")
            .Dependencies.Select(dependency => dependency.Id)
            .Should().Equal("thunderstore:Shared/Dep");
        plan.Packages.Single(package => package.Id == "thunderstore:Two/Second")
            .Dependencies.Select(dependency => dependency.Id)
            .Should().Equal("thunderstore:Shared/Dep");

        var applied = await apply.ApplyAsync(new ContentApplyRequest(
            $"{pack.Id}/shared",
            selections,
            ContentVersionPolicies.Exact,
            AllowDownload: true,
            Confirmed: true), null);

        applied.Applied.Should().BeTrue();
        applied.Packages.Select(package => package.Id).Should().BeEquivalentTo(
            plan.Packages.Select(package => package.Id));
        var context = runtime.InspectContext(pack);
        var document = context.Profiles.Read("shared");
        document.Packages.Select(package => package.Key).Should().BeEquivalentTo(
            ["Keep/Other", "One/First", "Two/Second", "Shared/Dep"]);
        document.Packages.Count(package => package.Key == "Shared/Dep").Should().Be(1);
        var profileRoot = context.Layout.ProfileRoot("shared");
        File.ReadAllText(Path.Combine(profileRoot, "BepInEx/plugins/Keep-Other/keep.dll"))
            .Should().Be("keep");
        File.ReadAllText(Path.Combine(profileRoot, "BepInEx/plugins/One-First/first.dll"))
            .Should().Be("first");
        File.ReadAllText(Path.Combine(profileRoot, "BepInEx/plugins/Two-Second/second.dll"))
            .Should().Be("second");
        File.ReadAllText(Path.Combine(profileRoot, "BepInEx/plugins/Shared-Dep/shared.dll"))
            .Should().Be("shared");
    }

    [Fact]
    public async Task CycleConflictRefusesPlanAndApplyWithoutChangingProfile()
    {
        using var root = new TempRoot();
        using var http = new HttpClient();
        var client = new FakeThunderstoreClient()
            .Add("Keep", "Other", "1.0.0",
                RecipeTestRuntime.Archive(("plugins/keep.dll", "keep")))
            .Add("Cyc", "A", "1.0.0",
                RecipeTestRuntime.Archive(("plugins/a.dll", "a")),
                dependencies: "Cyc-B-1.0.0")
            .Add("Cyc", "B", "1.0.0",
                RecipeTestRuntime.Archive(("plugins/b.dll", "b")),
                dependencies: "Cyc-A-1.0.0");
        var runtime = RecipeTestRuntime.Create(root.Path, http, _ => client);
        var pack = RecipeTestRuntime.Pack(runtime);
        var service = new RecipePackageService(runtime);
        (await service.ApplyExactAsync(
            pack,
            "shared",
            [new RecipePackagePin("Keep", "Other", "1.0.0", true)],
            replace: true,
            CancellationToken.None)).Succeeded.Should().BeTrue();
        RecipeTestRuntime.Activate(runtime, pack, "shared");
        var status = new RecipeGameStatus(runtime, pack);
        var game = status.Should().BeAssignableTo<IContentGame>().Subject;
        var apply = status.Should().BeAssignableTo<IContentApply>().Subject;
        ContentSelection[] selections =
        [
            new("thunderstore:Cyc/A", "1.0.0"),
            new("thunderstore:Cyc/B", "1.0.0"),
        ];
        var context = runtime.InspectContext(pack);
        var profileFile = context.Layout.ProfileFile("shared");
        var before = await File.ReadAllBytesAsync(profileFile);

        var plan = await game.ResolveAsync(new ContentPlanRequest(
            $"{pack.Id}/shared", selections, ContentVersionPolicies.Exact));

        plan.CanApply.Should().BeFalse();
        plan.Conflicts.Should().OnlyContain(conflict => conflict.Kind == "cycle");
        plan.Conflicts.Select(conflict => conflict.PackageId).Should().BeEquivalentTo(
            ["thunderstore:Cyc/A", "thunderstore:Cyc/B"]);

        var refusal = await FluentActions.Awaiting(() => apply.ApplyAsync(
                new ContentApplyRequest(
                    $"{pack.Id}/shared",
                    selections,
                    ContentVersionPolicies.Exact,
                    AllowDownload: true,
                    Confirmed: true), null))
            .Should().ThrowAsync<ContentCapabilityException>();
        refusal.Which.Code.Should().Be(ContentErrorCodes.Unresolvable);
        refusal.Which.Message.Should().Contain("cycle");
        (await File.ReadAllBytesAsync(profileFile)).Should().Equal(before);
        context.Profiles.Read("shared").Packages.Select(package => package.Key)
            .Should().Equal("Keep/Other");
        Directory.Exists(Path.Combine(
            context.Layout.ProfileRoot("shared"), "BepInEx/plugins/Cyc-A")).Should().BeFalse();
        Directory.Exists(Path.Combine(
            context.Layout.ProfileRoot("shared"), "BepInEx/plugins/Cyc-B")).Should().BeFalse();
    }

    [Fact]
    public async Task VersionConflictRefusesApplyWithoutTouchingExistingProfile()
    {
        using var root = new TempRoot();
        using var http = new HttpClient();
        var client = new FakeThunderstoreClient()
            .Add("Keep", "Other", "1.0.0",
                RecipeTestRuntime.Archive(("plugins/keep.dll", "keep")))
            .Add("One", "First", "1.0.0",
                RecipeTestRuntime.Archive(("plugins/first.dll", "first")),
                dependencies: "Shared-Dep-1.0.0")
            .Add("Two", "Second", "1.0.0",
                RecipeTestRuntime.Archive(("plugins/second.dll", "second")),
                dependencies: "Shared-Dep-2.0.0")
            .Add("Shared", "Dep", "1.0.0",
                RecipeTestRuntime.Archive(("plugins/shared-one.dll", "one")), latest: false)
            .Add("Shared", "Dep", "2.0.0",
                RecipeTestRuntime.Archive(("plugins/shared-two.dll", "two")));
        var runtime = RecipeTestRuntime.Create(root.Path, http, _ => client);
        var pack = RecipeTestRuntime.Pack(runtime);
        var service = new RecipePackageService(runtime);
        (await service.ApplyExactAsync(
            pack,
            "shared",
            [new RecipePackagePin("Keep", "Other", "1.0.0", true)],
            replace: true,
            CancellationToken.None)).Succeeded.Should().BeTrue();
        RecipeTestRuntime.Activate(runtime, pack, "shared");
        var status = new RecipeGameStatus(runtime, pack);
        var game = status.Should().BeAssignableTo<IContentGame>().Subject;
        var apply = status.Should().BeAssignableTo<IContentApply>().Subject;
        ContentSelection[] selections =
        [
            new("thunderstore:One/First", "1.0.0"),
            new("thunderstore:Two/Second", "1.0.0"),
        ];
        var context = runtime.InspectContext(pack);
        var profileFile = context.Layout.ProfileFile("shared");
        var before = await File.ReadAllBytesAsync(profileFile);

        var plan = await game.ResolveAsync(new ContentPlanRequest(
            $"{pack.Id}/shared", selections, ContentVersionPolicies.Exact));

        plan.CanApply.Should().BeFalse();
        plan.Conflicts.Should().Contain(conflict => conflict.Kind == "version");

        await FluentActions.Awaiting(() => apply.ApplyAsync(
                new ContentApplyRequest(
                    $"{pack.Id}/shared",
                    selections,
                    ContentVersionPolicies.Exact,
                    AllowDownload: true,
                    Confirmed: true), null))
            .Should().ThrowAsync<ContentCapabilityException>()
            .Where(exception => exception.Code == ContentErrorCodes.Unresolvable
                && exception.Message.Contains("2.0.0"));
        (await File.ReadAllBytesAsync(profileFile)).Should().Equal(before);
        context.Profiles.Read("shared").Packages.Select(package => package.Key)
            .Should().Equal("Keep/Other");
    }

    [Fact]
    public async Task StaleActiveMarkerIsRepairedOnlyOnApplyAndPreservesExistingRoots()
    {
        using var root = new TempRoot();
        using var http = new HttpClient();
        var client = new FakeThunderstoreClient()
            .Add("Keep", "Other", "1.0.0",
                RecipeTestRuntime.Archive(("plugins/keep.dll", "keep")))
            .Add("One", "First", "1.0.0",
                RecipeTestRuntime.Archive(("plugins/first.dll", "first")))
            .Add("Two", "Second", "1.0.0",
                RecipeTestRuntime.Archive(("plugins/second.dll", "second")));
        var runtime = RecipeTestRuntime.Create(root.Path, http, _ => client);
        var pack = RecipeTestRuntime.Pack(runtime);
        (await new RecipePackageService(runtime).ApplyExactAsync(
            pack,
            "alpha",
            [new RecipePackagePin("Keep", "Other", "1.0.0", true)],
            replace: true,
            CancellationToken.None)).Succeeded.Should().BeTrue();
        var context = runtime.InspectContext(pack);
        File.WriteAllText(context.Layout.ActiveProfileFile, "ghost");
        var status = new RecipeGameStatus(runtime, pack);
        var game = status.Should().BeAssignableTo<IContentGame>().Subject;
        var apply = status.Should().BeAssignableTo<IContentApply>().Subject;
        ContentSelection[] selections =
        [
            new("thunderstore:One/First", "1.0.0"),
            new("thunderstore:Two/Second", "1.0.0"),
        ];

        var plan = await game.ResolveAsync(new ContentPlanRequest(
            ContentInstanceIds.Single, selections, ContentVersionPolicies.Exact));

        plan.CanApply.Should().BeTrue();
        plan.Next.Should().Contain("--instance " + ContentInstanceIds.Single);
        File.ReadAllText(context.Layout.ActiveProfileFile).Should().Be("ghost");
        var empty = await game.ResolveAsync(new ContentPlanRequest(
            ContentInstanceIds.Single, [], ContentVersionPolicies.Exact));
        empty.CanApply.Should().BeTrue();
        empty.Packages.Should().BeEmpty();
        empty.Warnings.Should().Contain(warning => warning.Contains("does not exist"));

        var applied = await apply.ApplyAsync(new ContentApplyRequest(
            ContentInstanceIds.Single,
            selections,
            ContentVersionPolicies.Exact,
            AllowDownload: true,
            Confirmed: true), null);

        applied.Applied.Should().BeTrue();
        Directory.Exists(context.Layout.ProfileRoot("ghost")).Should().BeFalse();
        File.ReadAllText(context.Layout.ActiveProfileFile).Trim().Should().Be("alpha");
        context.Profiles.Read("alpha").Packages.Select(package => package.Key)
            .Should().BeEquivalentTo(["Keep/Other", "One/First", "Two/Second"]);
        var profileRoot = context.Layout.ProfileRoot("alpha");
        File.ReadAllText(Path.Combine(profileRoot, "BepInEx/plugins/Keep-Other/keep.dll"))
            .Should().Be("keep");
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

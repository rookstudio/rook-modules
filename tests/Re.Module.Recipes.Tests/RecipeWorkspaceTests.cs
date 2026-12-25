using System.Text;
using System.Text.Json;
using FluentAssertions;
using Re.Abi;
using Re.Application.Launching;
using Re.Contracts.Commands;
using Re.GameFamilies.Loaders;
using Re.GameFamilies.Recipes;
using Re.GameFamilies.Thunderstore;
using Re.GameKit;
using Re.Kernel.Contracts;
using Re.Module.Loaders;
using Re.Module.Sdk;
using Re.Module.Testing;
using Re.Module.Thunderstore;
using Re.Platform;
using Re.Platform.Local;
using Re.Product;
using Re.Vocab.Core;

namespace Re.Module.Recipes.Tests;

/// <summary>The recipe workspace composition: profile targets, lifecycle and switch gates,
/// truthful catalog categories and a registered, launch-gated install route. Every fixture is
/// hermetic: fake store roots, fake Thunderstore clients and recording process starters.</summary>
public sealed class RecipeWorkspaceTests
{
    [Fact]
    public async Task RepositoryPublishesTheRecipeWorkspaceLayoutAndSingleInstallIdentity()
    {
        await using var fixture = await ModuleFixture.StartAsync(steamAvailable: false);
        Directory.CreateDirectory(Path.Combine(fixture.Data, "repo"));
        var status = await fixture.GameAsync("repo");

        var inspected = await status.InspectAsync();

        inspected.Capabilities.Workspace.Should().NotBeNull();
        var layout = inspected.Capabilities.Workspace!;
        layout.HomeTitle.Should().Be("Profiles");
        layout.TargetKind.Should().Be(GameTargetKind.Profile);
        layout.Shelf.Should().Be(GameShelfStyle.Compact);
        layout.Catalog.Should().Be(GameShelfStyle.Compact);
        layout.Emblem.Should().Be(GameEmblemStyle.Layers);
        layout.Pages.Should().Equal(
            GameWorkspacePage.Content,
            GameWorkspacePage.Targets,
            GameWorkspacePage.Extensions,
            GameWorkspacePage.Advanced);
        layout.SubtitleKeys.Should().Equal("loaderSummary", "enabledSummary");
        layout.CreateFields.Should().BeEmpty();
        layout.Groupings.Should().BeEmpty();
        inspected.Capabilities.ContributesInstances.Should().BeTrue();
        inspected.Capabilities.SupervisesProcess.Should().BeFalse();

        var instance = inspected.Instances.Should().ContainSingle().Subject;
        instance.Id.Should().Be(ContentInstanceIds.Single);
        instance.Facts["loaderSummary"].Should().Be("BepInEx");
        inspected.SelectedInstanceId.Should().Be(ContentInstanceIds.Single);
        inspected.SelectedSubject.Should().BeNull();
        inspected.Facts["profile"].Should().BeEmpty();
        inspected.Ready.Should().BeFalse();
        inspected.Targets.Select(target => target.Id).Should().Equal(
            RecipeContent.VanillaTargetId,
            ContentInstanceIds.Single);

        var vanilla = inspected.Targets.Single(target =>
            target.Id == RecipeContent.VanillaTargetId);
        vanilla.Name.Should().Be("Vanilla");
        vanilla.Kind.Should().Be(GameTargetKind.Global);
        vanilla.Isolation.Should().Be(GameTargetIsolation.GlobalMutation);
        vanilla.Active.Should().BeTrue();
        vanilla.Installed.Should().BeFalse();
        vanilla.Rules.CanCreate.Should().BeTrue("the first profile can be created without a loader");
        vanilla.Rules.CanSelect.Should().BeFalse();
        vanilla.Rules.CanDelete.Should().BeFalse();
        vanilla.Facts["loaderSummary"].Should().Be("Vanilla");
        vanilla.Facts["enabledMods"].Should().Be("0");
        vanilla.Facts["enabledSummary"].Should().Be("No mods");
        vanilla.Facts.Should().NotContainKey("launch.kind");
        vanilla.Capabilities.Should().BeEmpty();

        var alias = inspected.Targets.Single(target => target.Id == "install");
        alias.Id.Should().Be("install");
        alias.Kind.Should().Be(GameTargetKind.Instance);
        alias.Active.Should().BeTrue();
        alias.Installed.Should().BeFalse();
        alias.Rules.CanCreate.Should().BeTrue("the first profile can be created without a loader");
        alias.Rules.CanSelect.Should().BeTrue();
        alias.Rules.CanDelete.Should().BeFalse();
        alias.Rules.AllowsAutoApply.Should().BeTrue();
        alias.Facts["loaderSummary"].Should().Be("BepInEx");
        alias.Facts["enabledMods"].Should().Be("0");
        alias.Facts["enabledSummary"].Should().Be("No mods");
        alias.Facts.Should().NotContainKey("launch.kind");
        alias.HasCapability(GameTargetCapabilities.Launch).Should().BeFalse();

        var content = (IContentGame)status;
        var profiles = await content.ListProfilesAsync();
        profiles.Should().ContainSingle().Which.InstanceId.Should().Be(ContentInstanceIds.Single);
        profiles[0].Categories.Should().ContainSingle();
        profiles[0].Categories[0].Kind.Should().Be(ContentKinds.Mod);
        profiles[0].Categories[0].Title.Should().Be("Mods");
        profiles[0].Categories[0].Catalogs.Should().ContainSingle()
            .Which.Should().Be(new ContentCatalog("thunderstore", "Thunderstore"));
    }

    [Fact]
    public async Task RepositoryProfileTargetsAreExactActiveFirstAndLaunchRouted()
    {
        await using var fixture = await ModuleFixture.StartAsync(steamAvailable: true);
        var pack = Pack("repo");
        WriteSteamApp(fixture.SteamRoot, pack, "repo");
        var status = await fixture.GameAsync("repo");
        var registry = fixture.Host.Services.Require<IGameTargetRegistry>();

        var initial = await status.InspectAsync();
        initial.Ready.Should().BeTrue();
        initial.Targets.Select(target => target.Id).Should().Equal(
            RecipeContent.VanillaTargetId,
            ContentInstanceIds.Single);
        var vanilla = initial.Targets.Single(target =>
            target.Id == RecipeContent.VanillaTargetId);
        vanilla.Kind.Should().Be(GameTargetKind.Global);
        vanilla.Active.Should().BeTrue();
        vanilla.Installed.Should().BeTrue();
        vanilla.Rules.CanCreate.Should().BeTrue();
        vanilla.Rules.CanSelect.Should().BeFalse();
        vanilla.Facts["launch.kind"].Should().Be(RecipeInstallLaunch.Kind);
        vanilla.Facts["launch.subject"].Should().Be(RecipeInstallLaunch.VanillaSubject(pack));
        vanilla.HasCapability(GameTargetCapabilities.Launch).Should().BeTrue();
        vanilla.Capabilities.Should().Equal(GameTargetCapabilities.Launch);
        var alias = initial.Targets.Single(target => target.Id == "install");
        alias.Active.Should().BeTrue();
        alias.Facts["launch.kind"].Should().Be(RecipeInstallLaunch.Kind);
        alias.Facts["launch.subject"].Should().Be(RecipeInstallLaunch.InstallSubject(pack));
        alias.HasCapability(GameTargetCapabilities.Launch).Should().BeTrue();

        var shared = await registry.CreateAsync(
            pack.EcosystemId,
            new GameTargetCreateRequest("shared"));
        shared.Id.Should().Be($"{pack.Id}/shared");
        shared.Name.Should().Be("shared");
        shared.Kind.Should().Be(GameTargetKind.Profile);
        shared.Isolation.Should().Be(GameTargetIsolation.Switched);
        shared.Active.Should().BeFalse();
        shared.Detail.Should().Contain("0 enabled");
        shared.Facts["profile"].Should().Be("shared");
        shared.Facts["loaderSummary"].Should().Be("BepInEx");
        shared.Facts["enabledMods"].Should().Be("0");
        shared.Facts["enabledSummary"].Should().Be("No mods");
        shared.Facts["launch.kind"].Should().Be(RecipeInstallLaunch.Kind);
        shared.Facts["launch.subject"].Should().Be($"{pack.Id}/shared");
        shared.Facts["launch.select"].Should().Be("true");
        shared.Rules.CanSelect.Should().BeTrue();
        shared.Rules.CanCreate.Should().BeTrue();
        shared.Rules.CanDelete.Should().BeTrue();
        shared.Rules.RequiresClosedGame.Should().BeTrue();
        shared.Rules.AllowsAutoApply.Should().BeTrue();
        shared.CheckpointSets.Should().Equal(ContentInstanceIds.Single);
        shared.Capabilities.Should().Contain(GameTargetCapabilities.Share);
        shared.Capabilities.Should().Contain(GameTargetCapabilities.Backup);
        shared.Capabilities.Should().Contain(GameTargetCapabilities.Content);
        shared.HasCapability(GameTargetCapabilities.Launch).Should().BeTrue();

        await registry.CreateAsync(pack.EcosystemId, new GameTargetCreateRequest("other"));
        var selected = await registry.SelectAsync(pack.EcosystemId, shared.Id);
        selected.Id.Should().Be(shared.Id);
        selected.Active.Should().BeTrue();
        selected.Facts["launch.kind"].Should().Be(RecipeInstallLaunch.Kind);
        selected.Facts["launch.subject"].Should().Be($"{pack.Id}/shared");
        selected.Facts.Should().NotContainKey("launch.select");
        selected.HasCapability(GameTargetCapabilities.Launch).Should().BeTrue();

        var refreshed = await status.InspectAsync();
        refreshed.Targets.Select(target => target.Id).Should().Equal(
            $"{pack.Id}/shared",
            $"{pack.Id}/other",
            RecipeContent.VanillaTargetId,
            ContentInstanceIds.Single);
        var active = refreshed.Targets[0];
        active.Active.Should().BeTrue();
        active.Facts["launch.kind"].Should().Be(RecipeInstallLaunch.Kind);
        active.Facts["launch.subject"].Should().Be($"{pack.Id}/shared");
        active.Facts.Should().NotContainKey("launch.select");
        var inactive = refreshed.Targets.Single(target => target.Id == $"{pack.Id}/other");
        inactive.Active.Should().BeFalse();
        inactive.Facts["launch.kind"].Should().Be(RecipeInstallLaunch.Kind);
        inactive.Facts["launch.subject"].Should().Be($"{pack.Id}/other");
        inactive.Facts["launch.select"].Should().Be("true");
        inactive.HasCapability(GameTargetCapabilities.Launch).Should().BeTrue();
        var refreshedVanilla = refreshed.Targets.Single(target =>
            target.Id == RecipeContent.VanillaTargetId);
        refreshedVanilla.Active.Should().BeFalse("an active named profile owns the default choice");
        refreshedVanilla.Kind.Should().Be(GameTargetKind.Global);
        refreshedVanilla.Facts["launch.kind"].Should().Be(RecipeInstallLaunch.Kind);
        refreshedVanilla.Facts["launch.subject"].Should().Be(
            RecipeInstallLaunch.VanillaSubject(pack));
        var refreshedAlias = refreshed.Targets.Single(target => target.Id == "install");
        refreshedAlias.Active.Should().BeFalse("an active named profile owns the default choice");
        refreshedAlias.Kind.Should().Be(GameTargetKind.Instance);
        refreshedAlias.Installed.Should().BeTrue();
        refreshedAlias.Facts["launch.kind"].Should().Be(RecipeInstallLaunch.Kind);
        refreshedAlias.Facts["launch.subject"].Should().Be(RecipeInstallLaunch.InstallSubject(pack));
        refreshed.SelectedSubject.Should().Be(
            new GameSubjectRef("recipe:profile", "shared", "shared"));

        var content = (IContentGame)status;
        var profiles = await content.ListProfilesAsync();
        profiles.Should().HaveCount(2);
        foreach (var profile in profiles)
        {
            profile.Categories.Should().ContainSingle();
            var category = profile.Categories[0];
            category.Kind.Should().Be(ContentKinds.Mod);
            category.Title.Should().Be("Mods");
            var catalog = category.Catalogs.Should().ContainSingle().Subject;
            catalog.Id.Should().Be("thunderstore");
            catalog.Title.Should().Be("Thunderstore");
            catalog.UnavailableReason.Should().BeNull();
            profile.Warnings.Should().BeEmpty();
        }
        profiles.Single(profile => profile.InstanceId == $"{pack.Id}/shared")
            .IsActive.Should().BeTrue();
        profiles.Single(profile => profile.InstanceId == $"{pack.Id}/other")
            .Entries.Should().BeEmpty();

        // The registered launch subject resolves through the real platform route to the store
        // handoff description; this is a dry preview, so no process is started.
        var preview = await fixture.Host.Launch.LaunchAsync(new ApplicationLaunchRequest(
            new LaunchTarget($"{pack.Id}/shared", RecipeInstallLaunch.Kind),
            AllowLaunch: false));
        preview.Refusal.Should().BeNull();
        preview.Preview.Should().NotBeNull();
        preview.Source.Should().Be(RecipeLaunchPlugin.Id);
        preview.Subject.Kind.Should().Be(RecipeInstallLaunch.Kind);
        preview.Subject.Id.Should().Be($"{pack.Id}/shared");
        preview.Preview!.Description.Ownership.Should().Be(ProcessOwnership.Handoff);
        preview.Preview.Description.Play!.InstanceId.Should().Be($"{pack.Id}/shared");
        preview.Preview.Description.Play.GameId.Should().Be(pack.EcosystemId);
        preview.Preview.Description.Play.Tracking.Should().Be(PlayTracking.External);
        preview.Preview.Description.Arguments.Should().Contain("steam://run/"
            + pack.Game.Stores[0].AppId.Value);

        var kinds = fixture.Host.Host
            .ExtensionPoint<SubjectKindDeclaration>(VocabularyPoints.SubjectKinds)
            .Contributions;
        kinds.Should().Contain(item => item.Source == RecipeLaunchPlugin.Id
            && item.Value.Kind == RecipeInstallLaunch.Kind
            && item.Value.Aspects.Contains(Aspects.Launchable));
        var exported = fixture.Host.Host.Services(RecipeLaunchPlugin.Id);
        exported.GetService(typeof(ILaunchable)).Should().BeOfType<RecipeInstallLaunch>();
        exported.GetService(typeof(IStorageBoundaryProvider)).Should().BeOfType<RecipeLaunchStorage>();

        // A stale active marker is reported truthfully and never rewritten by a read.
        var activeFile = Path.Combine(fixture.Data, "repo", "active-profile");
        File.WriteAllText(activeFile, "missing");
        var stale = await status.InspectAsync();
        stale.Facts["profile"].Should().BeEmpty();
        stale.SelectedSubject.Should().BeNull();
        stale.Targets.Where(target => target.Kind == GameTargetKind.Profile)
            .Should().OnlyContain(target => !target.Active);
        stale.Targets.Where(target => target.Kind == GameTargetKind.Profile)
            .Should().OnlyContain(target =>
                target.Facts["launch.kind"] == RecipeInstallLaunch.Kind
                && target.Facts["launch.select"] == "true");
        var staleAlias = stale.Targets.Single(target => target.Id == "install");
        staleAlias.Active.Should().BeTrue();
        staleAlias.Facts.Should().NotContainKey("launch.kind");
        var staleVanilla = stale.Targets.Single(target =>
            target.Id == RecipeContent.VanillaTargetId);
        staleVanilla.Active.Should().BeTrue();
        staleVanilla.Facts["launch.kind"].Should().Be(RecipeInstallLaunch.Kind);
        staleVanilla.Facts["launch.subject"].Should().Be(
            RecipeInstallLaunch.VanillaSubject(pack));
        File.ReadAllText(activeFile).Should().Be("missing");
        Directory.Exists(Path.Combine(fixture.Data, "repo", "profiles", "default"))
            .Should().BeFalse();
        var staleProfiles = await content.ListProfilesAsync();
        staleProfiles.Should().HaveCount(2);
        staleProfiles.Should().OnlyContain(profile => !profile.IsActive);

        // Removing an active profile directory makes its target stale: selecting it refuses
        // instead of creating or switching to something else.
        var selectedOther = await registry.SelectAsync(pack.EcosystemId, $"{pack.Id}/other");
        selectedOther.Active.Should().BeTrue();
        Directory.Delete(Path.Combine(fixture.Data, "repo", "profiles", "shared"), recursive: true);
        var afterDelete = await status.InspectAsync();
        afterDelete.Targets.Should().NotContain(target => target.Id == $"{pack.Id}/shared");
        var missingSelect = () => registry.SelectAsync(pack.EcosystemId, $"{pack.Id}/shared");
        (await missingSelect.Should().ThrowAsync<GameTargetException>())
            .Where(exception => exception.Code == GameTargetErrorCodes.NoTarget);
        var delete = () => registry.DeleteAsync(pack.EcosystemId, $"{pack.Id}/other");
        (await delete.Should().ThrowAsync<GameTargetException>())
            .Where(exception => exception.Code == GameTargetErrorCodes.NoDelete);
    }

    [Fact]
    public async Task FirstProfileCreationWorksWithoutGameOrLoaderButSelectionNeedsGameDirectory()
    {
        await using var fixture = await ModuleFixture.StartAsync(steamAvailable: false);
        Directory.CreateDirectory(Path.Combine(fixture.Data, "repo"));
        var status = await fixture.GameAsync("repo");
        var lifecycle = status.Should().BeAssignableTo<IGameTargetLifecycle>().Subject;
        var selection = status.Should().BeAssignableTo<IGameTargetSwitch>().Subject;
        var before = await status.InspectAsync();
        before.Ready.Should().BeFalse();
        var vanillaBefore = before.Targets.Single(target =>
            target.Id == RecipeContent.VanillaTargetId);
        vanillaBefore.Rules.CanCreate.Should().BeTrue();
        vanillaBefore.Installed.Should().BeFalse();
        vanillaBefore.Facts.Should().NotContainKey("launch.kind");
        before.Targets.Single(target => target.Id == "install")
            .Rules.CanCreate.Should().BeTrue();

        var created = await lifecycle.CreateTargetAsync(new GameTargetCreateRequest("shared"));

        created.Id.Should().Be("repo/shared");
        created.Active.Should().BeFalse();
        created.Kind.Should().Be(GameTargetKind.Profile);
        created.Facts.Should().NotContainKeys("launch.kind", "launch.subject", "launch.select");
        File.Exists(Path.Combine(
            fixture.Data, "repo", "profiles", "shared", "profile.json")).Should().BeTrue();
        var afterCreate = await status.InspectAsync();
        afterCreate.Targets.Should().Contain(target => target.Id == "repo/shared");
        afterCreate.Targets.Single(target => target.Id == "install").Active.Should().BeTrue();
        afterCreate.Targets.Single(target => target.Id == RecipeContent.VanillaTargetId)
            .Rules.CanCreate.Should().BeFalse("profiles now exist");

        var select = () => selection.SelectTargetAsync("repo/shared");
        (await select.Should().ThrowAsync<GameTargetException>())
            .Where(exception => exception.Code == GameTargetErrorCodes.SelectFailed
                && exception.Message.Contains("not installed", StringComparison.OrdinalIgnoreCase));
        File.Exists(Path.Combine(fixture.Data, "repo", "active-profile")).Should().BeFalse();

        var wrongKind = () => lifecycle.CreateTargetAsync(
            new GameTargetCreateRequest("instance", GameTargetKind.Instance));
        (await wrongKind.Should().ThrowAsync<GameTargetException>())
            .Where(exception => exception.Code == GameTargetErrorCodes.NoCreate);
        var withOptions = () => lifecycle.CreateTargetAsync(new GameTargetCreateRequest(
            "optioned",
            GameTargetKind.Profile,
            new Dictionary<string, string> { ["group"] = "Friends" }));
        (await withOptions.Should().ThrowAsync<GameTargetException>())
            .Where(exception => exception.Code == GameTargetErrorCodes.NoCreate);
        var badName = () => lifecycle.CreateTargetAsync(new GameTargetCreateRequest("../escape"));
        (await badName.Should().ThrowAsync<GameTargetException>())
            .Where(exception => exception.Code == GameTargetErrorCodes.NoCreate);
        var duplicate = () => lifecycle.CreateTargetAsync(new GameTargetCreateRequest("shared"));
        (await duplicate.Should().ThrowAsync<GameTargetException>())
            .Where(exception => exception.Code == GameTargetErrorCodes.CreateFailed);
        var renamed = await lifecycle.CreateTargetAsync(new GameTargetCreateRequest("Friends")
        {
            Source = new(created.Id, GameTargetCapabilities.Rename),
        });
        renamed.Id.Should().Be(created.Id);
        renamed.Name.Should().Be("Friends");
        var copy = await lifecycle.CreateTargetAsync(new GameTargetCreateRequest("solo")
        {
            Source = new(created.Id, GameTargetCapabilities.Duplicate),
        });
        copy.Id.Should().Be("repo/solo");
        await lifecycle.DeleteTargetAsync(copy.Id);
        var remaining = (await status.InspectAsync()).Targets;
        remaining.Should().NotContain(t => t.Id == copy.Id);
        remaining.Should().Contain(t => t.Id == created.Id && t.Name == "Friends");
    }

    [Fact]
    public async Task LifecycleAndReadsHonorEffectsClosedGameAndNoSilentWrites()
    {
        using var root = new TempRoot();
        using var http = new HttpClient();
        var clean = RecipeTestRuntime.Create(Path.Combine(root.Path, "clean"), http);
        var cleanPack = RecipeTestRuntime.Pack(clean);
        var cleanStatus = new RecipeGameStatus(clean, cleanPack);

        _ = await cleanStatus.InspectAsync();
        var cleanContent = (IContentGame)cleanStatus;
        var cleanProfiles = await cleanContent.ListProfilesAsync();
        cleanProfiles.Should().ContainSingle()
            .Which.InstanceId.Should().Be(ContentInstanceIds.Single);
        cleanProfiles[0].Categories.Should().ContainSingle()
            .Which.Catalogs.Should().ContainSingle()
            .Which.UnavailableReason.Should().BeNull();
        Directory.Exists(clean.LayoutRoot(cleanPack)).Should().BeFalse();
        Directory.Exists(Path.Combine(root.Path, "clean", "data")).Should().BeFalse();

        var disabled = RecipeTestRuntime.Create(
            Path.Combine(root.Path, "disabled"),
            http,
            allowEffects: false);
        var disabledPack = RecipeTestRuntime.Pack(disabled);
        var disabledContext = disabled.InspectContext(disabledPack);
        _ = disabledContext.Profiles.Create("shared");
        var disabledStatus = new RecipeGameStatus(disabled, disabledPack);
        var disabledLifecycle = (IGameTargetLifecycle)disabledStatus;
        var disabledSwitch = (IGameTargetSwitch)disabledStatus;
        var disabledCreate = () => disabledLifecycle.CreateTargetAsync(
            new GameTargetCreateRequest("blocked"));
        (await disabledCreate.Should().ThrowAsync<GameTargetException>())
            .Where(exception => exception.Code == GameTargetErrorCodes.CreateFailed
                && exception.Message.Contains("disabled", StringComparison.OrdinalIgnoreCase));
        var disabledSelect = () => disabledSwitch.SelectTargetAsync("repo/shared");
        (await disabledSelect.Should().ThrowAsync<GameTargetException>())
            .Where(exception => exception.Code == GameTargetErrorCodes.SelectFailed
                && exception.Message.Contains("disabled", StringComparison.OrdinalIgnoreCase));
        var disabledCard = await disabledStatus.InspectAsync();
        disabledCard.Targets.Should().OnlyContain(target =>
            !target.Facts.ContainsKey("launch.kind")
            && !target.HasCapability(GameTargetCapabilities.Launch));

        var steamRoot = Path.Combine(root.Path, "steam-running");
        var pack = RecipeTestRuntime.Pack(clean);
        WriteSteamApp(steamRoot, pack, "repo");
        var processes = new TestProcessQuery();
        var running = RecipeTestRuntime.Create(
            Path.Combine(root.Path, "running"),
            http,
            configuration: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["RL_STEAM_ROOT"] = steamRoot,
            },
            stores: RecipeTestProviders.Stores(steamRoot),
            processes: processes);
        var runningPack = RecipeTestRuntime.Pack(running);
        var runningContext = running.InspectContext(runningPack);
        _ = runningContext.Profiles.Create("shared");
        _ = runningContext.Profiles.Activate("shared", adopt: false);
        processes.Set("REPO", 4242);
        var runningStatus = new RecipeGameStatus(running, runningPack);
        var runningSelect = () => ((IGameTargetSwitch)runningStatus).SelectTargetAsync("repo/shared");
        (await runningSelect.Should().ThrowAsync<GameTargetException>())
            .Where(exception => exception.Code == GameTargetErrorCodes.SelectFailed
                && exception.Message.Contains("Close the game", StringComparison.OrdinalIgnoreCase));
        var runningCard = await runningStatus.InspectAsync();
        runningCard.Targets.Should().Contain(target => target.Id == "repo/shared" && target.Installed);
        runningCard.Targets.Should().OnlyContain(target =>
            !target.Facts.ContainsKey("launch.kind")
            && !target.HasCapability(GameTargetCapabilities.Launch));

        var runningPlay = new RecipeInstallLaunch(running);
        var describeRunning = () => runningPlay.DescribeAsync(
            new EntityRef(RecipeInstallLaunch.Kind, "repo/shared"),
            new LaunchRequest(),
            CancellationToken.None);
        (await describeRunning.Should().ThrowAsync<InvalidOperationException>())
            .Where(exception => exception.Message.Contains("already running", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task LaunchRunnerRequiresTheSelectedProfileGateAndEffects()
    {
        using var root = new TempRoot();
        using var http = new HttpClient();
        var steamRoot = Path.Combine(root.Path, "steam");
        var pack = Pack("valheim");
        WriteSteamApp(steamRoot, pack, "valheim");
        var gameDirectory = Path.Combine(steamRoot, "steamapps", "common", "valheim");
        var executable = Path.Combine(
            gameDirectory,
            OperatingSystem.IsWindows() ? "valheim.exe" : "valheim.x86_64");
        WriteExecutableScript(executable, "exit 0");
        var runtime = RecipeTestRuntime.Create(
            root.Path,
            http,
            configuration: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["RL_STEAM_ROOT"] = steamRoot,
            },
            stores: RecipeTestProviders.Stores(steamRoot));
        var context = runtime.InspectContext(pack);
        _ = context.Profiles.Create("shared");
        _ = context.Profiles.Create("other");
        _ = context.Profiles.Activate("shared", adopt: false);
        var game = new RecipeGameStatus(runtime, pack);
        var inspected = await game.InspectAsync();
        var sharedTarget = inspected.Targets.Single(target => target.Id == "valheim/shared");
        sharedTarget.Active.Should().BeTrue();
        sharedTarget.Facts["launch.kind"].Should().Be(RecipeInstallLaunch.Kind);
        sharedTarget.Facts["launch.subject"].Should().Be("valheim/shared");
        var otherTarget = inspected.Targets.Single(target => target.Id == "valheim/other");
        otherTarget.Active.Should().BeFalse();
        otherTarget.Facts["launch.kind"].Should().Be(RecipeInstallLaunch.Kind);
        otherTarget.Facts["launch.subject"].Should().Be("valheim/other");
        otherTarget.Facts["launch.select"].Should().Be("true");
        otherTarget.HasCapability(GameTargetCapabilities.Launch).Should().BeTrue();
        inspected.Targets.Single(target => target.Id == "install").Active.Should().BeFalse();
        var vanillaTarget = inspected.Targets.Single(target =>
            target.Id == RecipeContent.VanillaTargetId);
        vanillaTarget.Active.Should().BeFalse();
        vanillaTarget.Facts["launch.kind"].Should().Be(RecipeInstallLaunch.Kind);
        vanillaTarget.Facts["launch.subject"].Should().Be(RecipeInstallLaunch.VanillaSubject(pack));
        inspected.Ready.Should().BeTrue();

        var gate = new ScriptedLaunchGate(new LaunchGateDecision(true));
        var runner = new RecipeInstallLaunch(runtime, gate);
        var sharedSubject = new EntityRef(RecipeInstallLaunch.Kind, "valheim/shared");
        var request = new LaunchRequest();

        var approved = await runner.DescribeAsync(sharedSubject, request, CancellationToken.None);

        approved.Executable.Should().Be(executable);
        approved.WorkingArea.Should().Be(gameDirectory);
        approved.Ownership.Should().Be(ProcessOwnership.Platform);
        approved.Arguments.Should().BeEmpty();
        approved.Environment["SteamAppId"].Should().Be(pack.Game.Stores[0].AppId.Value);
        approved.Play.Should().NotBeNull();
        approved.Play!.GameId.Should().Be(pack.EcosystemId);
        approved.Play.InstanceId.Should().Be("valheim/shared");
        approved.Play.InstanceName.Should().Be("shared");
        approved.Play.Loader.Should().Be("BepInEx");
        approved.Play.Tracking.Should().Be(PlayTracking.Supervised);
        gate.Calls.Should().Be(0, "describe is a read-only preview");

        _ = context.Profiles.Activate("other", adopt: false);
        var staleDescribe = () => runner.DescribeAsync(sharedSubject, request, CancellationToken.None);
        (await staleDescribe.Should().ThrowAsync<InvalidOperationException>())
            .Where(exception => exception.Message.Contains("not the active profile", StringComparison.OrdinalIgnoreCase));
        var starter = new RecordingStarter();
        var wrongProfile = await runner.StartAsync(
            sharedSubject, request, approved, starter, CancellationToken.None);
        wrongProfile.Started.Should().BeFalse();
        wrongProfile.Error.Should().Contain("not the active profile");
        starter.Specs.Should().BeEmpty();
        gate.Calls.Should().Be(0);

        // The install alias resolves the current active profile; a profile change between
        // preview and start must refuse rather than silently launch the other profile.
        var aliasSubject = new EntityRef(RecipeInstallLaunch.Kind, RecipeInstallLaunch.InstallSubject(pack));
        var aliasApproved = await runner.DescribeAsync(aliasSubject, request, CancellationToken.None);
        aliasApproved.Play!.InstanceId.Should().Be("valheim/other");
        _ = context.Profiles.Activate("shared", adopt: false);
        var switched = await runner.StartAsync(
            aliasSubject, request, aliasApproved, starter, CancellationToken.None);
        switched.Started.Should().BeFalse();
        switched.Error.Should().Contain("changed after approval");
        starter.Specs.Should().BeEmpty();

        var blockedGate = new ScriptedLaunchGate(new LaunchGateDecision(
            false,
            "A mandatory client update is pending.",
            "rl content status --game eco:valheim --instance install"));
        var blockedRunner = new RecipeInstallLaunch(runtime, blockedGate);
        var freshApproved = await blockedRunner.DescribeAsync(sharedSubject, request, CancellationToken.None);
        var blocked = await blockedRunner.StartAsync(
            sharedSubject, request, freshApproved, starter, CancellationToken.None);
        blocked.Started.Should().BeFalse();
        blocked.Error.Should().Contain("A mandatory client update is pending.");
        blocked.Error.Should().Contain("rl content status --game eco:valheim --instance install");
        blockedGate.Calls.Should().Be(1);
        blockedGate.GameIds.Should().Equal(pack.EcosystemId);
        blockedGate.InstanceIds.Should().Equal(ContentInstanceIds.Single);
        starter.Specs.Should().BeEmpty();

        var allowedGate = new ScriptedLaunchGate(new LaunchGateDecision(true));
        var allowedRunner = new RecipeInstallLaunch(runtime, allowedGate);
        var started = await allowedRunner.StartAsync(
            sharedSubject, request, freshApproved, starter, CancellationToken.None);
        started.Started.Should().BeTrue();
        started.Error.Should().BeNull();
        allowedGate.Calls.Should().Be(1);
        allowedGate.GameIds.Should().Equal(pack.EcosystemId);
        allowedGate.InstanceIds.Should().Equal(ContentInstanceIds.Single);
        var spec = starter.Specs.Should().ContainSingle().Subject;
        spec.Executable.Should().Be(freshApproved.Executable);
        spec.Arguments.Should().Equal(freshApproved.Arguments);
        spec.WorkingArea.Should().Be(freshApproved.WorkingArea);
        spec.Environment.Should().BeEquivalentTo(freshApproved.Environment);
        spec.Ownership.Should().Be(ProcessOwnership.Platform);
        spec.WaitForExit.Should().BeTrue();

        var inactiveRoot = Path.Combine(root.Path, "inactive");
        var inactive = RecipeTestRuntime.Create(
            inactiveRoot,
            http,
            configuration: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["RL_STEAM_ROOT"] = steamRoot,
            },
            stores: RecipeTestProviders.Stores(steamRoot));
        var inactiveContext = inactive.InspectContext(pack);
        _ = inactiveContext.Profiles.Create("shared");
        var inactiveCard = await new RecipeGameStatus(inactive, pack).InspectAsync();
        var inactiveProfile = inactiveCard.Targets.Single(target =>
            target.Id == "valheim/shared");
        inactiveProfile.Facts["launch.kind"].Should().Be(RecipeInstallLaunch.Kind);
        inactiveProfile.Facts["launch.subject"].Should().Be("valheim/shared");
        inactiveProfile.Facts["launch.select"].Should().Be("true");
        var inactiveVanilla = inactiveCard.Targets.Single(target =>
            target.Id == RecipeContent.VanillaTargetId);
        inactiveVanilla.Facts["launch.kind"].Should().Be(RecipeInstallLaunch.Kind);
        inactiveVanilla.Facts["launch.subject"].Should().Be(
            RecipeInstallLaunch.VanillaSubject(pack));
        inactiveCard.Targets.Single(target => target.Id == "install")
            .Facts.Should().NotContainKey("launch.kind");
        var inactiveRunner = new RecipeInstallLaunch(inactive);
        var inactiveDescribe = () => inactiveRunner.DescribeAsync(
            aliasSubject, request, CancellationToken.None);
        (await inactiveDescribe.Should().ThrowAsync<InvalidOperationException>())
            .Where(exception => exception.Message.Contains("none is active", StringComparison.OrdinalIgnoreCase));

        var disabled = RecipeTestRuntime.Create(
            Path.Combine(root.Path, "disabled"),
            http,
            configuration: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["RL_STEAM_ROOT"] = steamRoot,
            },
            stores: RecipeTestProviders.Stores(steamRoot),
            allowEffects: false);
        var disabledContext = disabled.InspectContext(pack);
        _ = disabledContext.Profiles.Create("shared");
        _ = disabledContext.Profiles.Activate("shared", adopt: false);
        var disabledStatus = new RecipeGameStatus(disabled, pack);
        var disabledCard = await disabledStatus.InspectAsync();
        disabledCard.Targets.Should().OnlyContain(target =>
            !target.Facts.ContainsKey("launch.kind")
            && !target.HasCapability(GameTargetCapabilities.Launch));
        var disabledRunner = new RecipeInstallLaunch(disabled);
        var disabledDescribe = () => disabledRunner.DescribeAsync(
            sharedSubject, request, CancellationToken.None);
        (await disabledDescribe.Should().ThrowAsync<InvalidOperationException>())
            .Where(exception => exception.Message.Contains("disabled", StringComparison.OrdinalIgnoreCase));
        var disabledStart = await disabledRunner.StartAsync(
            sharedSubject, request, approved, new RecordingStarter(), CancellationToken.None);
        disabledStart.Started.Should().BeFalse();
        disabledStart.Error.Should().Contain("disabled");
    }

    [Fact]
    public async Task LaunchRunnerRevalidatesTheApprovedSubjectAfterAnAwaitedGate()
    {
        using var root = new TempRoot();
        using var http = new HttpClient();
        var steamRoot = Path.Combine(root.Path, "steam");
        var pack = Pack("valheim");
        WriteSteamApp(steamRoot, pack, "valheim");
        var gameDirectory = Path.Combine(steamRoot, "steamapps", "common", "valheim");
        WriteExecutableScript(
            Path.Combine(
                gameDirectory,
                OperatingSystem.IsWindows() ? "valheim.exe" : "valheim.x86_64"),
            "exit 0");
        var runtime = RecipeTestRuntime.Create(
            root.Path,
            http,
            configuration: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["RL_STEAM_ROOT"] = steamRoot,
            },
            stores: RecipeTestProviders.Stores(steamRoot));
        var context = runtime.InspectContext(pack);
        _ = context.Profiles.Create("shared");
        _ = context.Profiles.Create("other");
        RecipeTestRuntime.Activate(runtime, pack, "shared");
        var request = new LaunchRequest();

        var namedGate = new ScriptedLaunchGate(
            new LaunchGateDecision(true),
            () => RecipeTestRuntime.Activate(runtime, pack, "other"));
        var namedRunner = new RecipeInstallLaunch(runtime, namedGate);
        var namedSubject = new EntityRef(RecipeInstallLaunch.Kind, "valheim/shared");
        var namedApproved = await namedRunner.DescribeAsync(
            namedSubject,
            request,
            CancellationToken.None);
        var namedStarter = new RecordingStarter();

        var named = await namedRunner.StartAsync(
            namedSubject,
            request,
            namedApproved,
            namedStarter,
            CancellationToken.None);

        named.Started.Should().BeFalse();
        named.Error.Should().Contain("not the active profile");
        namedStarter.Specs.Should().BeEmpty();
        namedGate.Calls.Should().Be(1);

        RecipeTestRuntime.Activate(runtime, pack, "shared");
        var aliasGate = new ScriptedLaunchGate(
            new LaunchGateDecision(true),
            () => RecipeTestRuntime.Activate(runtime, pack, "other"));
        var aliasRunner = new RecipeInstallLaunch(runtime, aliasGate);
        var aliasSubject = new EntityRef(
            RecipeInstallLaunch.Kind,
            RecipeInstallLaunch.InstallSubject(pack));
        var aliasApproved = await aliasRunner.DescribeAsync(
            aliasSubject,
            request,
            CancellationToken.None);
        aliasApproved.Play!.InstanceId.Should().Be("valheim/shared");
        var aliasStarter = new RecordingStarter();

        var alias = await aliasRunner.StartAsync(
            aliasSubject,
            request,
            aliasApproved,
            aliasStarter,
            CancellationToken.None);

        alias.Started.Should().BeFalse();
        alias.Error.Should().Contain("changed after approval");
        aliasStarter.Specs.Should().BeEmpty();
        aliasGate.Calls.Should().Be(1);
    }

    [Fact]
    public async Task RepositoryStatusNamesActiveProfileAndUnmanagedLoader()
    {
        using var root = new TempRoot();
        using var http = new HttpClient();
        var steamRoot = Path.Combine(root.Path, "steam");
        var pack = Pack("repo");
        WriteSteamApp(steamRoot, pack, "repo");
        var gameDirectory = Path.Combine(steamRoot, "steamapps", "common", "repo");
        var preloader = Path.Combine(
            gameDirectory,
            "BepInEx",
            "core",
            "BepInEx.Preloader.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(preloader)!);
        File.WriteAllText(preloader, "manual");
        foreach (var file in pack.Loader.TopLevelFiles)
        {
            var path = Path.Combine(gameDirectory, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "manual");
        }
        var runtime = RecipeTestRuntime.Create(
            root.Path,
            http,
            configuration: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["RL_STEAM_ROOT"] = steamRoot,
            },
            stores: RecipeTestProviders.Stores(steamRoot));
        _ = runtime.InspectContext(pack).Profiles.Create("shared");
        RecipeTestRuntime.Activate(runtime, pack, "shared");
        var status = await new RecipeGameStatus(runtime, pack).InspectAsync();

        status.Summary.Should().Contain("not Rook-managed");
        status.Summary.Should().Contain(pack.DisplayName);
        status.Steps.Should().Contain(step =>
            step.Done && step.Label == "Profile active: shared");
    }

    [Fact]
    public async Task CatalogCategoriesAndSearchAreTruthfulForExactProfilesAndMissingProviders()
    {
        using var root = new TempRoot();
        using var http = new HttpClient();
        var client = new FakeThunderstoreClient()
            .Add("Author", "Mod", "1.0.0", RecipeTestRuntime.Archive(("plugins/mod.dll", "one")))
            .WithSearch(new ThunderstorePackageSummary("Author", "Mod", "A mod", 12, null, false, null));
        var runtime = RecipeTestRuntime.Create(root.Path, http, _ => client);
        var pack = RecipeTestRuntime.Pack(runtime);
        var game = new RecipeGameStatus(runtime, pack);
        var content = game.Should().BeAssignableTo<IContentGame>().Subject;

        var emptyProfiles = await content.ListProfilesAsync();
        var empty = emptyProfiles.Should().ContainSingle().Subject;
        empty.InstanceId.Should().Be(ContentInstanceIds.Single);
        empty.Entries.Should().BeEmpty();
        var category = empty.Categories.Should().ContainSingle().Subject;
        category.Kind.Should().Be(ContentKinds.Mod);
        category.Title.Should().Be("Mods");
        category.Catalogs.Should().ContainSingle().Which.Should().Be(
            new ContentCatalog("thunderstore", "Thunderstore"));
        Directory.Exists(runtime.LayoutRoot(pack)).Should().BeFalse();

        var service = new RecipePackageService(runtime);
        var applied = await service.ApplyExactAsync(
            pack,
            "alpha",
            [new RecipePackagePin("Author", "Mod", "1.0.0", true)],
            replace: true,
            CancellationToken.None);
        applied.Succeeded.Should().BeTrue(applied.Detail);
        var context = runtime.InspectContext(pack);
        _ = context.Profiles.Create("beta");
        _ = context.Profiles.Create("empty");
        RecipeTestRuntime.Activate(runtime, pack, "alpha");
        var activeFile = Path.Combine(runtime.LayoutRoot(pack), "active-profile");
        var activeBefore = File.ReadAllText(activeFile);

        var profiles = await content.ListProfilesAsync();
        profiles.Select(profile => profile.InstanceId).Should().BeEquivalentTo(
            new[] { "repo/alpha", "repo/beta", "repo/empty" });
        foreach (var profile in profiles)
        {
            profile.Categories.Should().ContainSingle()
                .Which.Catalogs.Should().ContainSingle()
                .Which.UnavailableReason.Should().BeNull();
        }
        profiles.Single(profile => profile.InstanceId == "repo/alpha").IsActive.Should().BeTrue();
        profiles.Single(profile => profile.InstanceId == "repo/beta").IsActive.Should().BeFalse();
        var emptyProfile = profiles.Single(profile => profile.InstanceId == "repo/empty");
        emptyProfile.Entries.Should().BeEmpty();
        emptyProfile.Warnings.Should().BeEmpty();

        var searched = await content.SearchAsync(new ContentQuery("repo/beta", "Mod")
        {
            Source = "thunderstore",
            Kind = ContentKinds.Mod,
        });
        searched.Should().ContainSingle().Which.Id.Should().Be("thunderstore:Author/Mod");
        File.ReadAllText(activeFile).Should().Be(activeBefore);
        (await content.SearchAsync(new ContentQuery("repo/beta", "Mod") { Kind = " " }))
            .Should().ContainSingle();
        (await content.SearchAsync(new ContentQuery("repo/beta", "Mod")
        {
            Kind = ContentKinds.Modpack,
        })).Should().BeEmpty();

        var unknownProfile = () => content.SearchAsync(new ContentQuery("repo/missing", "Mod"));
        (await unknownProfile.Should().ThrowAsync<ContentCapabilityException>())
            .Where(exception => exception.Code == ContentErrorCodes.NoInstance);
        var unknownSource = () => content.SearchAsync(new ContentQuery("repo/beta", "Mod")
        {
            Source = "other",
        });
        (await unknownSource.Should().ThrowAsync<ContentCapabilityException>())
            .Where(exception => exception.Code == ContentErrorCodes.Unresolvable);

        var noProvidersCatalog = PackCatalog.LoadEmbedded(
            typeof(RecipesModule).Assembly,
            PackVocabulary.Empty);
        var noProvidersPaths = new ProductPaths(
            Path.Combine(root.Path, "no-provider", "data"),
            Path.Combine(root.Path, "no-provider", "config"),
            Path.Combine(root.Path, "no-provider", "cache"));
        var noProviders = new RecipeRuntime(
            noProvidersPaths,
            new ModuleOptions(false, null, new Dictionary<string, string>(StringComparer.Ordinal)),
            noProvidersCatalog,
            PackVocabulary.Empty,
            http,
            processes: null,
            allowEffects: false,
            stores: RecipeTestProviders.Stores(Path.Combine(root.Path, "absent-steam")));
        var noProviderPack = noProviders.Find("repo")!;
        var noProviderContent = new RecipeGameStatus(noProviders, noProviderPack)
            .Should().BeAssignableTo<IContentGame>().Subject;
        var noProviderProfiles = await noProviderContent.ListProfilesAsync();
        var fallback = noProviderProfiles.Should().ContainSingle().Subject;
        var unavailable = fallback.Categories.Should().ContainSingle()
            .Which.Catalogs.Should().ContainSingle().Subject;
        unavailable.Id.Should().Be("thunderstore");
        unavailable.Title.Should().Be("Thunderstore");
        unavailable.UnavailableReason.Should().Contain("no registered provider");
        fallback.Sources.Should().BeEmpty();
        var noProviderSearch = () => noProviderContent.SearchAsync(
            new ContentQuery(ContentInstanceIds.Single, "Mod"));
        (await noProviderSearch.Should().ThrowAsync<ContentCapabilityException>())
            .Where(exception => exception.Code == ContentErrorCodes.Unresolvable
                && exception.Message.Contains("no registered provider", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task CleanSteamInstallPlaysVanillaThroughDedicatedGlobalTargetWithoutProfileOrLoader()
    {
        await using var fixture = await ModuleFixture.StartAsync(steamAvailable: true);
        var repo = Pack("repo");
        var valheim = Pack("valheim");
        WriteSteamApp(fixture.SteamRoot, repo, "repo");
        WriteSteamApp(fixture.SteamRoot, valheim, "valheim");
        var valheimDirectory = Path.Combine(fixture.SteamRoot, "steamapps", "common", "valheim");
        var valheimExecutable = Path.Combine(
            valheimDirectory,
            OperatingSystem.IsWindows() ? "valheim.exe" : "valheim.x86_64");
        WriteExecutableScript(valheimExecutable, "exit 0");

        var repoCard = await (await fixture.GameAsync("repo")).InspectAsync();
        repoCard.Ready.Should().BeTrue();
        var repoVanilla = repoCard.Targets.Single(target =>
            target.Id == RecipeContent.VanillaTargetId);
        repoVanilla.Kind.Should().Be(GameTargetKind.Global);
        repoVanilla.Active.Should().BeTrue();
        repoVanilla.Installed.Should().BeTrue();
        repoVanilla.Rules.CanCreate.Should().BeTrue();
        repoVanilla.Facts["launch.kind"].Should().Be(RecipeInstallLaunch.Kind);
        repoVanilla.Facts["launch.subject"].Should().Be(RecipeInstallLaunch.VanillaSubject(repo));
        repoVanilla.HasCapability(GameTargetCapabilities.Launch).Should().BeTrue();
        repoVanilla.Capabilities.Should().Equal(GameTargetCapabilities.Launch);
        Directory.Exists(Path.Combine(fixture.Data, "repo", "profiles")).Should().BeFalse();
        File.Exists(Path.Combine(fixture.Data, "repo", "active-profile")).Should().BeFalse();

        var repoPreview = await fixture.Host.Launch.LaunchAsync(new ApplicationLaunchRequest(
            new LaunchTarget(RecipeInstallLaunch.VanillaSubject(repo), RecipeInstallLaunch.Kind),
            AllowLaunch: false));
        repoPreview.Refusal.Should().BeNull();
        repoPreview.Preview.Should().NotBeNull();
        repoPreview.Preview!.Description.Ownership.Should().Be(ProcessOwnership.Handoff);
        repoPreview.Preview.Description.Play!.InstanceId.Should().Be(
            RecipeContent.VanillaTargetId);
        repoPreview.Preview.Description.Play.InstanceName.Should().Be("Vanilla");
        repoPreview.Preview.Description.Play.Loader.Should().Be("Vanilla");
        repoPreview.Preview.Description.Play.Tracking.Should().Be(PlayTracking.External);
        repoPreview.Preview.Description.Arguments.Should().Contain(
            "steam://run/" + repo.Game.Stores[0].AppId.Value);
        Directory.Exists(Path.Combine(fixture.Data, "repo", "profiles")).Should().BeFalse();
        File.Exists(Path.Combine(fixture.Data, "repo", "active-profile")).Should().BeFalse();

        var valheimCard = await (await fixture.GameAsync("valheim")).InspectAsync();
        valheimCard.Ready.Should().BeTrue();
        var valheimVanilla = valheimCard.Targets.Single(target =>
            target.Id == RecipeContent.VanillaTargetId);
        valheimVanilla.Facts["launch.subject"].Should().Be(
            RecipeInstallLaunch.VanillaSubject(valheim));

        var valheimPreview = await fixture.Host.Launch.LaunchAsync(new ApplicationLaunchRequest(
            new LaunchTarget(
                RecipeInstallLaunch.VanillaSubject(valheim),
                RecipeInstallLaunch.Kind),
            AllowLaunch: false));
        valheimPreview.Refusal.Should().BeNull();
        valheimPreview.Preview!.Description.Executable.Should().Be(valheimExecutable);
        valheimPreview.Preview.Description.WorkingArea.Should().Be(valheimDirectory);
        valheimPreview.Preview.Description.Ownership.Should().Be(ProcessOwnership.Platform);
        valheimPreview.Preview.Description.Arguments.Should().BeEmpty();
        valheimPreview.Preview.Description.Environment["SteamAppId"].Should().Be(
            valheim.Game.Stores[0].AppId.Value);
        valheimPreview.Preview.Description.Play!.InstanceId.Should().Be(
            RecipeContent.VanillaTargetId);
        valheimPreview.Preview.Description.Play.InstanceName.Should().Be("Vanilla");
        valheimPreview.Preview.Description.Play.Loader.Should().Be("Vanilla");
        valheimPreview.Preview.Description.Play.Tracking.Should().Be(PlayTracking.Supervised);
        Directory.Exists(Path.Combine(fixture.Data, "valheim", "profiles")).Should().BeFalse();
        File.Exists(Path.Combine(fixture.Data, "valheim", "active-profile")).Should().BeFalse();
    }

    [Fact]
    public async Task UnmanagedLoaderBlocksVanillaAndProfileLaunchAdvertisements()
    {
        using var root = new TempRoot();
        using var http = new HttpClient();
        var steamRoot = Path.Combine(root.Path, "steam");
        var pack = Pack("valheim");
        WriteSteamApp(steamRoot, pack, "valheim");
        var gameDirectory = Path.Combine(steamRoot, "steamapps", "common", "valheim");
        WriteExecutableScript(
            Path.Combine(
                gameDirectory,
                OperatingSystem.IsWindows() ? "valheim.exe" : "valheim.x86_64"),
            "exit 0");
        var preloader = Path.Combine(
            gameDirectory,
            "BepInEx",
            "core",
            "BepInEx.Preloader.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(preloader)!);
        File.WriteAllText(preloader, "manual");
        foreach (var file in pack.Loader.TopLevelFiles)
        {
            var path = Path.Combine(gameDirectory, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "manual");
        }
        var runtime = RecipeTestRuntime.Create(
            root.Path,
            http,
            configuration: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["RL_STEAM_ROOT"] = steamRoot,
            },
            stores: RecipeTestProviders.Stores(steamRoot));
        var context = runtime.InspectContext(pack);
        _ = context.Profiles.Create("shared");
        RecipeTestRuntime.Activate(runtime, pack, "shared");
        var card = await new RecipeGameStatus(runtime, pack).InspectAsync();

        card.Ready.Should().BeFalse();
        card.Targets.Should().OnlyContain(target =>
            !target.Facts.ContainsKey("launch.kind")
            && !target.HasCapability(GameTargetCapabilities.Launch));
        var runner = new RecipeInstallLaunch(runtime);
        var vanilla = () => runner.DescribeAsync(
            new EntityRef(RecipeInstallLaunch.Kind, RecipeInstallLaunch.VanillaSubject(pack)),
            new LaunchRequest(),
            CancellationToken.None);
        (await vanilla.Should().ThrowAsync<InvalidOperationException>())
            .Where(exception => exception.Message.Contains(
                "mod support files",
                StringComparison.OrdinalIgnoreCase));
        var profile = () => runner.DescribeAsync(
            new EntityRef(
                RecipeInstallLaunch.Kind,
                RecipeInstallLaunch.ProfileSubject(pack, "shared")),
            new LaunchRequest(),
            CancellationToken.None);
        (await profile.Should().ThrowAsync<InvalidOperationException>())
            .Where(exception => exception.Message.Contains(
                "does not manage",
                StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task EnabledProfileWithoutLoaderIsNotLaunchableAndNeverFallsBackToVanilla()
    {
        using var root = new TempRoot();
        using var http = new HttpClient();
        var steamRoot = Path.Combine(root.Path, "steam");
        var pack = Pack("valheim");
        WriteSteamApp(steamRoot, pack, "valheim");
        var gameDirectory = Path.Combine(steamRoot, "steamapps", "common", "valheim");
        WriteExecutableScript(
            Path.Combine(
                gameDirectory,
                OperatingSystem.IsWindows() ? "valheim.exe" : "valheim.x86_64"),
            "exit 0");
        var client = new FakeThunderstoreClient().Add(
            "Author",
            "Mod",
            "1.0.0",
            RecipeTestRuntime.Archive(("plugins/mod.dll", "one")));
        var runtime = RecipeTestRuntime.Create(
            root.Path,
            http,
            _ => client,
            configuration: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["RL_STEAM_ROOT"] = steamRoot,
            },
            stores: RecipeTestProviders.Stores(steamRoot));
        var service = new RecipePackageService(runtime, _ => RecipeTestProviders.Source(client));
        var applied = await service.ApplyExactAsync(
            pack,
            "modded",
            [new RecipePackagePin("Author", "Mod", "1.0.0", true)],
            replace: true,
            CancellationToken.None);
        applied.Succeeded.Should().BeTrue(applied.Detail);
        var context = runtime.InspectContext(pack);
        _ = context.Profiles.Create("empty");
        RecipeTestRuntime.Activate(runtime, pack, "modded");
        var game = new RecipeGameStatus(runtime, pack);
        var card = await game.InspectAsync();

        card.Ready.Should().BeFalse();
        var modded = card.Targets.Single(target => target.Id == "valheim/modded");
        modded.Active.Should().BeTrue();
        modded.Facts["enabledMods"].Should().Be("1");
        modded.Facts.Should().NotContainKeys("launch.kind", "launch.subject", "launch.select");
        modded.HasCapability(GameTargetCapabilities.Launch).Should().BeFalse();
        var empty = card.Targets.Single(target => target.Id == "valheim/empty");
        empty.Active.Should().BeFalse();
        empty.Facts["launch.kind"].Should().Be(RecipeInstallLaunch.Kind);
        empty.Facts["launch.subject"].Should().Be("valheim/empty");
        empty.Facts["launch.select"].Should().Be("true");
        var vanilla = card.Targets.Single(target =>
            target.Id == RecipeContent.VanillaTargetId);
        vanilla.Active.Should().BeFalse();
        vanilla.Facts["launch.kind"].Should().Be(RecipeInstallLaunch.Kind);
        vanilla.Facts["launch.subject"].Should().Be(RecipeInstallLaunch.VanillaSubject(pack));
        card.Targets.Single(target => target.Id == "install")
            .Facts.Should().NotContainKey("launch.kind");

        var runner = new RecipeInstallLaunch(runtime);
        var moddedDescribe = () => runner.DescribeAsync(
            new EntityRef(
                RecipeInstallLaunch.Kind,
                RecipeInstallLaunch.ProfileSubject(pack, "modded")),
            new LaunchRequest(),
            CancellationToken.None);
        (await moddedDescribe.Should().ThrowAsync<InvalidOperationException>())
            .Where(exception => exception.Message.Contains(
                "enables 1 mod",
                StringComparison.OrdinalIgnoreCase));

        var commands = RecipeTestRuntime.Commands(runtime);
        var played = await commands.ExecuteAsync(new DynamicCommandInvocation(
            "recipe/recipe.play",
            new Dictionary<string, object?>
            {
                ["id"] = pack.Id,
                ["allow-launch"] = true,
            },
            [],
            false));
        var failure = played.Should().BeAssignableTo<RecipeActionResult>().Subject;
        failure.Succeeded.Should().BeFalse();
        failure.Error.Should().Contain("enables 1 mod");
    }

    [Fact]
    public async Task ManagedLoaderRoutesExactActiveProfileAndAdvertisesInactiveForSelection()
    {
        using var root = new TempRoot();
        using var http = new HttpClient();
        var steamRoot = Path.Combine(root.Path, "steam");
        var pack = Pack("valheim");
        WriteSteamApp(steamRoot, pack, "valheim");
        var gameDirectory = Path.Combine(steamRoot, "steamapps", "common", "valheim");
        var executableName = OperatingSystem.IsWindows() ? "valheim.exe" : "valheim.x86_64";
        WriteExecutableScript(Path.Combine(gameDirectory, executableName), "exit 0");
        var client = new FakeThunderstoreClient().Add(
            "Author",
            "Mod",
            "1.0.0",
            RecipeTestRuntime.Archive(("plugins/mod.dll", "one")));
        var runtime = RecipeTestRuntime.Create(
            root.Path,
            http,
            _ => client,
            configuration: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["RL_STEAM_ROOT"] = steamRoot,
            },
            stores: RecipeTestProviders.Stores(steamRoot));
        WriteManagedLoader(gameDirectory, runtime.LayoutRoot(pack), pack);
        var service = new RecipePackageService(runtime, _ => RecipeTestProviders.Source(client));
        var applied = await service.ApplyExactAsync(
            pack,
            "modded",
            [new RecipePackagePin("Author", "Mod", "1.0.0", true)],
            replace: true,
            CancellationToken.None);
        applied.Succeeded.Should().BeTrue(applied.Detail);
        var context = runtime.InspectContext(pack);
        _ = context.Profiles.Create("empty");
        RecipeTestRuntime.Activate(runtime, pack, "modded");
        var card = await new RecipeGameStatus(runtime, pack).InspectAsync();

        card.Ready.Should().BeTrue();
        var modded = card.Targets.Single(target => target.Id == "valheim/modded");
        modded.Active.Should().BeTrue();
        modded.Facts["launch.kind"].Should().Be(RecipeInstallLaunch.Kind);
        modded.Facts["launch.subject"].Should().Be("valheim/modded");
        modded.Facts.Should().NotContainKey("launch.select");
        modded.HasCapability(GameTargetCapabilities.Launch).Should().BeTrue();
        var empty = card.Targets.Single(target => target.Id == "valheim/empty");
        empty.Active.Should().BeFalse();
        empty.Facts["launch.kind"].Should().Be(RecipeInstallLaunch.Kind);
        empty.Facts["launch.subject"].Should().Be("valheim/empty");
        empty.Facts["launch.select"].Should().Be("true");
        empty.HasCapability(GameTargetCapabilities.Launch).Should().BeTrue();
        var vanilla = card.Targets.Single(target =>
            target.Id == RecipeContent.VanillaTargetId);
        vanilla.Facts.Should().NotContainKey("launch.kind");
        vanilla.HasCapability(GameTargetCapabilities.Launch).Should().BeFalse();

        var runner = new RecipeInstallLaunch(runtime);
        var preview = await runner.DescribeAsync(
            new EntityRef(RecipeInstallLaunch.Kind, "valheim/modded"),
            new LaunchRequest(),
            CancellationToken.None);
        preview.Executable.Should().Be(Path.Combine(gameDirectory, "start_game_bepinex.sh"));
        preview.WorkingArea.Should().Be(gameDirectory);
        preview.Arguments.Should().Equal(executableName);
        preview.Play!.InstanceId.Should().Be("valheim/modded");
        preview.Play.Loader.Should().Be("BepInEx");
        preview.Play.Tracking.Should().Be(PlayTracking.Supervised);

        var notActive = () => runner.DescribeAsync(
            new EntityRef(RecipeInstallLaunch.Kind, "valheim/empty"),
            new LaunchRequest(),
            CancellationToken.None);
        (await notActive.Should().ThrowAsync<InvalidOperationException>())
            .Where(exception => exception.Message.Contains(
                "not the active profile",
                StringComparison.OrdinalIgnoreCase));
    }

    private static GamePack Pack(string id) =>
        PackCatalog.LoadEmbedded(typeof(RecipesModule).Assembly, RecipeTestProviders.Vocabulary)
            .Find(id) ?? throw new InvalidOperationException($"Missing pack '{id}'.");

    private static void WriteManagedLoader(string gameDirectory, string launcherRoot, GamePack pack)
    {
        var files = new List<LoaderFile>();
        foreach (var relative in pack.Loader.AllowedPaths)
        {
            var path = Path.Combine(gameDirectory, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var bytes = Encoding.UTF8.GetBytes("fixture:" + relative);
            File.WriteAllBytes(path, bytes);
            files.Add(new LoaderFile(relative, AtomicFile.Sha256(bytes)));
        }
        Directory.CreateDirectory(launcherRoot);
        File.WriteAllText(
            Path.Combine(launcherRoot, "loader.json"),
            JsonSerializer.Serialize(
                new LoaderManifest(files) { Version = pack.Loader.Package.Version },
                SafeFiles.JsonOptions));
    }

    private static void WriteSteamApp(string steamRoot, GamePack pack, string installDir)
    {
        var appId = pack.Game.Stores[0].AppId.Value;
        var steamApps = Path.Combine(steamRoot, "steamapps");
        Directory.CreateDirectory(Path.Combine(steamApps, "common", installDir));
        File.WriteAllText(
            Path.Combine(steamApps, $"appmanifest_{appId}.acf"),
            $$"""
            "AppState"
            {
                "appid" "{{appId}}"
                "name" "{{pack.DisplayName}}"
                "StateFlags" "4"
                "installdir" "{{installDir}}"
                "buildid" "123"
                "LastUpdated" "1795704300"
            }
            """);
    }

    private static void WriteExecutableScript(string path, string body)
    {
        File.WriteAllText(path, "#!/bin/sh\n" + body + "\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                path,
                UnixFileMode.UserRead
                | UnixFileMode.UserWrite
                | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead
                | UnixFileMode.GroupExecute
                | UnixFileMode.OtherRead
                | UnixFileMode.OtherExecute);
        }
    }

    private sealed class ModuleFixture : IAsyncDisposable
    {
        private readonly TestProcessQuery _processes = new();

        private ModuleFixture(string root)
        {
            Root = root;
            SteamRoot = Path.Combine(root, "steam");
            Paths = ProductPaths.FromProfileRoot(root);
        }

        public string Root { get; }

        private ProductPaths Paths { get; }
        public string Data => Paths.Data;

        public string SteamRoot { get; }

        public ModuleTestHost Host { get; private set; } = null!;

        public static async Task<ModuleFixture> StartAsync(
            bool providers = true,
            bool allowEffects = true,
            bool steamAvailable = true)
        {
            var root = Path.Combine(
                Path.GetTempPath(),
                "recipes-workspace-tests-" + Guid.NewGuid().ToString("N"));
            var fixture = new ModuleFixture(root);
            if (steamAvailable)
                Directory.CreateDirectory(fixture.SteamRoot);
            var services = new ModuleServices();
            services.Provide(RecipeTestProviders.Stores(fixture.SteamRoot));
            services.Provide(fixture.Paths);
            services.Provide(new HttpClient());
            services.Provide<IProcessQuery>(fixture._processes);
            ILauncherModule[] modules = providers
                ? [new LoadersModule(), new ThunderstoreModule(), new RecipesModule()]
                : [new RecipesModule()];
            fixture.Host = await ModuleTestHost.StartAsync(
                modules,
                new ModuleTestHostOptions
                {
                    Services = services,
                    Configuration = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["RL_RECIPE_EFFECTS"] = allowEffects ? "1" : "0",
                        ["RL_STEAM_ROOT"] = fixture.SteamRoot,
                    },
                    Settings = ["RL_RECIPE_EFFECTS", "RL_STEAM_ROOT", "RELIB_STEAM_ROOT"],
                });
            return fixture;
        }

        public async Task<RecipeGameStatus> GameAsync(string packId)
        {
            var games = await Host.ListGamesAsync();
            return games.OfType<RecipeGameStatus>().Single(status =>
                string.Equals(status.Id, $"eco:{packId}", StringComparison.Ordinal));
        }

        public ValueTask DisposeAsync()
        {
            return DisposeCoreAsync();

            async ValueTask DisposeCoreAsync()
            {
                if (Host is not null)
                    await Host.DisposeAsync();
                if (Directory.Exists(Root))
                {
                    try
                    {
                        Directory.Delete(Root, recursive: true);
                    }
                    catch (IOException)
                    {
                    }
                    catch (UnauthorizedAccessException)
                    {
                    }
                }
            }
        }
    }

    private sealed class ScriptedLaunchGate(
        LaunchGateDecision decision,
        Action? onPrepare = null) : IGameLaunchGate
    {
        public int Calls { get; private set; }

        public List<string> GameIds { get; } = [];

        public List<string?> InstanceIds { get; } = [];

        public Task<LaunchGateDecision> PrepareLaunchAsync(
            string gameId,
            string? instanceId,
            CancellationToken ct = default)
        {
            Calls++;
            GameIds.Add(gameId);
            InstanceIds.Add(instanceId);
            onPrepare?.Invoke();
            return Task.FromResult(decision);
        }
    }

    private sealed class RecordingStarter : IProcessStarter
    {
        public List<ProcessSpec> Specs { get; } = [];

        public Task<ProcessOutcome> StartAsync(ProcessSpec spec, CancellationToken ct = default)
        {
            Specs.Add(spec);
            return Task.FromResult(new ProcessOutcome(
                Started: true,
                Successful: true,
                ExitCode: 0,
                StandardOutput: null,
                StandardError: null,
                Error: null,
                TimeSpan.Zero));
        }
    }

    private sealed class TempRoot : IDisposable
    {
        internal string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "recipes-workspace-direct-" + Guid.NewGuid().ToString("N"));

        public TempRoot() => Directory.CreateDirectory(Path);

        public void Dispose()
        {
            if (Directory.Exists(Path))
                Directory.Delete(Path, recursive: true);
        }
    }
}

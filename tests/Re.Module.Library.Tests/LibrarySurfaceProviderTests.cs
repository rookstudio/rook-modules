using System.Text.Json;
using FluentAssertions;
using Re.Abi;
using Re.Module.Library.Local;
using Re.Module.Sdk;
using Re.Module.Testing;
using Re.Platform.Local;
using Re.Product;
using Re.Testing;
using Re.Vocab.Core;

namespace Re.Module.Library.Tests;

public sealed class LibrarySurfaceProviderTests
{
    [Fact]
    public async Task SurfaceReflectsLocalAddWithoutReregisteringTheProvider()
    {
        await using var fixture = await StartAsync();
        var recipes = new LibraryRecipeStore(fixture.Store);
        fixture.Host.GameStatuses.AddProvider(new LibraryGameStatusProvider(recipes));
        (await fixture.Provider.ReadAsync()).Catalog!.Games.Should().BeEmpty();

        var local = new LocalLibrarySurfaceProvider(recipes);
        await local.ExchangeAsync(new SurfaceExchangeRequest(
            LocalLibrarySurfaceProvider.SurfaceId,
            LocalLibrarySurfaceProvider.AddAction,
            Options: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [LocalLibrarySurfaceProvider.NameOption] = "Local demo",
                [LocalLibrarySurfaceProvider.ExecutableOption] = "/bin/true",
            }));

        var refreshed = await fixture.Provider.ReadAsync();
        refreshed.Catalog!.Games.Should().ContainSingle().Which.Title.Should().Be("Local demo");
    }

    [Fact]
    public async Task ProviderPublishesCanonicalAliasesHiddenEntriesAndEmptyCatalog()
    {
        await using var fixture = await StartAsync();
        fixture.Host.GameStatuses.Add(new TestGame("eco:main", "Main Game")
        {
            Image = new ImageRef(ImageRole.Generic, "/art/main-cover.png"),
            Branding = new GameBranding
            {
                Logo = new ImageRef(ImageRole.Emblem, "/art/main-logo.png"),
                Backdrop = new ImageRef(ImageRole.Generic, "/art/main-backdrop.png"),
                Lettering = GameLettering.Block,
            },
        });
        fixture.Host.GameStatuses.Add(new TestGame("eco:hidden", "Hidden Game")
        {
            HiddenFact = true,
        });
        var identity = new GameExternalIdentity("store-app", "105600");
        fixture.Host.GameStatuses.Add(new TestGame("eco:terraria", "Terraria")
        {
            Source = GameCardSources.Recipe,
            Kind = "recipe",
            ExternalIdentity = identity,
        });
        fixture.Host.GameStatuses.Add(new TestGame("steam:105600", "Terraria")
        {
            Source = GameCardSources.Store,
            Kind = "store",
            OwningStore = "steam",
            ExternalIdentity = identity,
        });

        var surface = await fixture.Provider.ReadAsync();

        surface.Id.Should().Be("library.catalog");
        surface.Version.Should().Be(1);
        surface.Catalog.Should().NotBeNull();
        surface.Catalog!.Games.Select(game => game.Id).Should().Equal(
            "eco:hidden", "eco:main", "eco:terraria");
        var hidden = surface.Catalog.Games.Single(game => game.Id == "eco:hidden");
        hidden.Hidden.Should().BeTrue();
        hidden.Favorite.Should().BeFalse();

        var main = surface.Catalog.Games.Single(game => game.Id == "eco:main");
        main.GameId.Should().Be("eco:main");
        main.Title.Should().Be("Main Game");
        main.Image!.Source.Should().Be("/art/main-cover.png");
        main.Branding!.Logo!.Source.Should().Be("/art/main-logo.png");
        main.Branding.Backdrop!.Source.Should().Be("/art/main-backdrop.png");
        main.Branding.Lettering.Should().Be(GameLettering.Block);

        var terraria = surface.Catalog.Games.Should().ContainSingle(g => g.Title == "Terraria").Which;
        terraria.Id.Should().Be("eco:terraria");
        terraria.GameId.Should().Be("eco:terraria");
        terraria.Aliases.Should().Equal("steam:105600");

        // With no games and no collections the catalog role is still present, not absent.
        await using var empty = await StartAsync();
        var emptySurface = await empty.Provider.ReadAsync();
        emptySurface.Catalog.Should().NotBeNull();
        emptySurface.Catalog!.Games.Should().BeEmpty();
        emptySurface.Catalog.Collections.Should().BeEmpty();
    }

    [Fact]
    public async Task FavoritesAndArtOverridesUseTheSameOverlayAsTheCliAndPreserveRoles()
    {
        await using var fixture = await StartAsync();
        fixture.Host.GameStatuses.Add(new TestGame("eco:main", "Main Game")
        {
            Image = new ImageRef(ImageRole.Generic, "/art/source-cover.png"),
            Branding = new GameBranding
            {
                Logo = new ImageRef(ImageRole.Emblem, "/art/source-logo.png"),
                Backdrop = new ImageRef(ImageRole.Generic, "/art/source-backdrop.png"),
                Lettering = GameLettering.Ink,
            },
        });
        var identity = new GameExternalIdentity("store-app", "105600");
        fixture.Host.GameStatuses.Add(new TestGame("eco:terraria", "Terraria")
        {
            Source = GameCardSources.Recipe,
            Kind = "recipe",
            ExternalIdentity = identity,
        });
        fixture.Host.GameStatuses.Add(new TestGame("steam:105600", "Terraria")
        {
            Source = GameCardSources.Store,
            Kind = "store",
            ExternalIdentity = identity,
        });
        var overlay = new LibraryOverlayRepository(fixture.Store);

        // Provider favorite resolves the losing alias to the canonical winner and shares the CLI
        // list cache invalidation path.
        var favorited = await fixture.Provider.EditAsync(new SurfaceEdit(
            LibrarySurfaceProvider.SurfaceId, SurfaceEditKinds.SetFavorite)
        {
            ItemId = "steam:105600",
            Value = true,
        });
        favorited.Catalog!.Games.Single(game => game.Id == "eco:terraria").Favorite.Should().BeTrue();
        (await overlay.GetAsync("eco:terraria"))!.Favorite.Should().BeTrue();
        (await overlay.GetAsync("steam:105600")).Should().BeNull();

        var cliList = await fixture.Host.RunAsync("--json", "library", "list", "--include-hidden");
        cliList.Succeeded.Should().BeTrue(cliList.StandardOutput + cliList.StandardError);
        Payload(cliList.StandardOutput).GetProperty("games").EnumerateArray()
            .Single(game => game.GetProperty("id").GetString() == "eco:terraria")
            .GetProperty("favorite").GetBoolean().Should().BeTrue();

        var cliClear = await fixture.Host.RunAsync(
            "--json", "library", "organize", "eco:terraria", "--no-favorite",
            "--categories", "rpg,action", "--tags", "favorite");
        cliClear.Succeeded.Should().BeTrue(cliClear.StandardOutput + cliClear.StandardError);
        var afterCli = await fixture.Provider.ReadAsync();
        afterCli.Catalog!.Games.Single(game => game.Id == "eco:terraria").Favorite.Should().BeFalse();

        // Categories and tags stay on the CLI overlay and retain their own filter semantics.
        var filtered = await fixture.Host.RunAsync(
            "--json", "library", "list", "--category", "rpg", "--tag", "favorite");
        filtered.Succeeded.Should().BeTrue(filtered.StandardOutput + filtered.StandardError);
        Payload(filtered.StandardOutput).GetProperty("games").EnumerateArray()
            .Select(game => game.GetProperty("id").GetString()).Should().Contain("eco:terraria");

        // Favoriting through the provider does not disturb CLI categories or tags.
        await fixture.Provider.EditAsync(new SurfaceEdit(
            LibrarySurfaceProvider.SurfaceId, SurfaceEditKinds.SetFavorite)
        {
            ItemId = "eco:terraria",
            Value = true,
        });
        var overlayRow = (await overlay.GetAsync("eco:terraria"))!;
        overlayRow.Categories.Should().Equal("rpg", "action");
        overlayRow.Tags.Should().Equal("favorite");

        // Individual overlay artwork roles preserve the contribution's other roles.
        var logo = await fixture.Host.RunAsync(
            "library", "organize", "eco:main", "--logo", "/art/custom-logo.png");
        logo.Succeeded.Should().BeTrue(logo.StandardOutput + logo.StandardError);
        var withLogo = (await fixture.Provider.ReadAsync()).Catalog!.Games
            .Single(game => game.Id == "eco:main");
        withLogo.Branding!.Logo!.Source.Should().Be("/art/custom-logo.png");
        withLogo.Branding.Backdrop!.Source.Should().Be("/art/source-backdrop.png");
        withLogo.Image!.Source.Should().Be("/art/source-cover.png");

        var cover = await fixture.Host.RunAsync(
            "library", "organize", "eco:main", "--cover", "/art/custom-cover.png");
        cover.Succeeded.Should().BeTrue(cover.StandardOutput + cover.StandardError);
        var withCover = (await fixture.Provider.ReadAsync()).Catalog!.Games
            .Single(game => game.Id == "eco:main");
        withCover.Image!.Source.Should().Be("/art/custom-cover.png");
        withCover.Branding!.Logo!.Source.Should().Be("/art/custom-logo.png");
        withCover.Branding.Backdrop!.Source.Should().Be("/art/source-backdrop.png");

        var hero = await fixture.Host.RunAsync(
            "library", "organize", "eco:main", "--hero", "/art/custom-hero.png");
        hero.Succeeded.Should().BeTrue(hero.StandardOutput + hero.StandardError);
        var withHero = (await fixture.Provider.ReadAsync()).Catalog!.Games
            .Single(game => game.Id == "eco:main");
        withHero.Branding!.Backdrop!.Source.Should().Be("/art/custom-hero.png");
        withHero.Branding.Logo!.Source.Should().Be("/art/custom-logo.png");
        withHero.Image!.Source.Should().Be("/art/custom-cover.png");

        var clearedArt = await fixture.Host.RunAsync(
            "library", "organize", "eco:main", "--clear-artwork");
        clearedArt.Succeeded.Should().BeTrue(clearedArt.StandardOutput + clearedArt.StandardError);
        var icon = await fixture.Host.RunAsync(
            "library", "organize", "eco:main", "--icon", "/art/custom-icon.png");
        icon.Succeeded.Should().BeTrue(icon.StandardOutput + icon.StandardError);
        var withIcon = (await fixture.Provider.ReadAsync()).Catalog!.Games
            .Single(game => game.Id == "eco:main");
        withIcon.Image!.Source.Should().Be("/art/custom-icon.png");
        withIcon.Image.Role.Should().Be(ImageRole.Icon);
        withIcon.Branding!.Logo!.Source.Should().Be("/art/source-logo.png");
        withIcon.Branding.Backdrop!.Source.Should().Be("/art/source-backdrop.png");

        var cleared = await fixture.Host.RunAsync(
            "library", "organize", "eco:main", "--clear-artwork");
        cleared.Succeeded.Should().BeTrue(cleared.StandardOutput + cleared.StandardError);
        var restored = (await fixture.Provider.ReadAsync()).Catalog!.Games
            .Single(game => game.Id == "eco:main");
        restored.Image!.Source.Should().Be("/art/source-cover.png");
        restored.Branding!.Logo!.Source.Should().Be("/art/source-logo.png");
        restored.Branding.Backdrop!.Source.Should().Be("/art/source-backdrop.png");
        restored.Branding.Lettering.Should().Be(GameLettering.Ink);
    }

    [Fact]
    public async Task ModuleAndRecipeWinnersInheritRealStoreArtworkOverGeneratedIcons()
    {
        await using var fixture = await StartAsync();
        var moduleIdentity = new GameExternalIdentity("steam-app", "101");
        fixture.Host.GameStatuses.Add(new TestGame("eco:module", "Module Winner")
        {
            Source = GameCardSources.Module,
            Kind = "module",
            ExternalIdentity = moduleIdentity,
        });
        fixture.Host.GameStatuses.Add(new TestGame("steam:101", "Module Winner")
        {
            Source = GameCardSources.Store,
            Kind = "store",
            OwningStore = "steam",
            ExternalIdentity = moduleIdentity,
            Image = new ImageRef(ImageRole.Emblem, "/art/store-cover.jpg"),
            Branding = new GameBranding
            {
                Logo = new ImageRef(ImageRole.Emblem, "/art/store-logo.png"),
                Backdrop = new ImageRef(ImageRole.Generic, "/art/store-hero.jpg"),
            },
        });
        var recipeIdentity = new GameExternalIdentity("steam-app", "102");
        fixture.Host.GameStatuses.Add(new TestGame("eco:recipe", "Recipe Winner")
        {
            Source = GameCardSources.Recipe,
            Kind = "recipe",
            ExternalIdentity = recipeIdentity,
            Image = new ImageRef(ImageRole.Icon, "/art/pack-icon.png"),
        });
        fixture.Host.GameStatuses.Add(new TestGame("steam:102", "Recipe Winner")
        {
            Source = GameCardSources.Store,
            Kind = "store",
            OwningStore = "steam",
            ExternalIdentity = recipeIdentity,
            Image = new ImageRef(ImageRole.Emblem, "/art/recipe-cover.jpg"),
            Branding = new GameBranding
            {
                Logo = new ImageRef(ImageRole.Emblem, "/art/recipe-logo.png"),
                Backdrop = new ImageRef(ImageRole.Generic, "/art/recipe-hero.jpg"),
            },
        });
        fixture.Host.GameStatuses.Add(new TestGame("eco:icon-only", "Icon Only")
        {
            Source = GameCardSources.Recipe,
            Kind = "recipe",
            Image = new ImageRef(ImageRole.Icon, "/art/only-icon.png"),
        });

        var surface = await fixture.Provider.ReadAsync();

        var module = surface.Catalog!.Games.Single(game => game.Id == "eco:module");
        module.Image!.Source.Should().Be("/art/store-cover.jpg");
        module.Branding!.Logo!.Source.Should().Be("/art/store-logo.png");
        module.Branding.Backdrop!.Source.Should().Be("/art/store-hero.jpg");

        var recipe = surface.Catalog.Games.Single(game => game.Id == "eco:recipe");
        recipe.Aliases.Should().Equal("steam:102");
        recipe.Image!.Source.Should().Be("/art/recipe-cover.jpg");
        recipe.Image.Role.Should().Be(ImageRole.Emblem);
        recipe.Branding!.Logo!.Source.Should().Be("/art/recipe-logo.png");
        recipe.Branding.Backdrop!.Source.Should().Be("/art/recipe-hero.jpg");

        var iconOnly = surface.Catalog.Games.Single(game => game.Id == "eco:icon-only");
        iconOnly.Image!.Source.Should().Be("/art/only-icon.png");
        iconOnly.Image.Role.Should().Be(ImageRole.Icon);
    }

    [Fact]
    public async Task SteamAppIdentityWithoutStoreRowReadsTheLocalSteamArtworkCache()
    {
        var root = Path.Combine(
            Path.GetTempPath(), "re-library-tests", Guid.NewGuid().ToString("n"));
        var steam = Path.Combine(root, "steam");
        var cache = Path.Combine(steam, "appcache", "librarycache", "42");
        Directory.CreateDirectory(Path.Combine(steam, "steamapps"));
        Directory.CreateDirectory(cache);
        var cover = Path.Combine(cache, "library_600x900.jpg");
        var logo = Path.Combine(cache, "logo.png");
        var hero = Path.Combine(cache, "library_hero.jpg");
        Steam.Tests.SteamArtImages.WriteJpeg(cover, 60, 90);
        Steam.Tests.SteamArtImages.WritePng(logo, 80, 40);
        Steam.Tests.SteamArtImages.WriteJpeg(hero, 192, 62);
        try
        {
            await using var fixture = await StartAsync(
                configuration: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["RL_STEAM_ROOT"] = steam,
                },
                settings: ["RL_STEAM_ROOT"]);
            fixture.Host.GameStatuses.Add(new TestGame("eco:honkai-like", "Honkai-like")
            {
                Source = GameCardSources.Module,
                Kind = "module",
                ExternalIdentity = new GameExternalIdentity("steam-app", "42"),
            });

            var surface = await fixture.Provider.ReadAsync();

            var game = surface.Catalog!.Games.Single();
            game.Image!.Source.Should().Be(cover);
            game.Image.Role.Should().Be(ImageRole.Emblem);
            game.Branding!.Logo!.Source.Should().Be(logo);
            game.Branding.Backdrop!.Source.Should().Be(hero);
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public async Task ProviderSetFavoriteInvalidatesTheShortCatalogCache()
    {
        await using var fixture = await StartAsync();
        fixture.Host.GameStatuses.Add(new TestGame("eco:main", "Main Game"));

        (await fixture.Provider.ReadAsync()).Catalog!.Games.Single().Favorite.Should().BeFalse();

        await fixture.Provider.EditAsync(new SurfaceEdit(
            LibrarySurfaceProvider.SurfaceId, SurfaceEditKinds.SetFavorite)
        {
            ItemId = "eco:main",
            Value = true,
        });
        (await fixture.Provider.ReadAsync()).Catalog!.Games.Single().Favorite.Should().BeTrue();

        var list = await fixture.Host.RunAsync("--json", "library", "list");
        list.Succeeded.Should().BeTrue(list.StandardOutput + list.StandardError);
        Payload(list.StandardOutput).GetProperty("games").EnumerateArray().Single()
            .GetProperty("favorite").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task CliCollectionsIncludeEmptyMembershipCanonicalAliasesAndRenameDelete()
    {
        await using var fixture = await StartAsync();
        fixture.Host.GameStatuses.Add(new TestGame("eco:main", "Main Game"));
        var identity = new GameExternalIdentity("store-app", "105600");
        fixture.Host.GameStatuses.Add(new TestGame("eco:terraria", "Terraria")
        {
            Source = GameCardSources.Recipe,
            Kind = "recipe",
            ExternalIdentity = identity,
        });
        fixture.Host.GameStatuses.Add(new TestGame("steam:105600", "Terraria")
        {
            Source = GameCardSources.Store,
            Kind = "store",
            ExternalIdentity = identity,
        });

        var created = await fixture.Host.RunAsync(
            "--json", "library", "collection", "add", "Favorites");
        created.Succeeded.Should().BeTrue(created.StandardOutput + created.StandardError);
        var createdRow = Payload(created.StandardOutput).GetProperty("collections")
            .EnumerateArray().Single();
        createdRow.GetProperty("name").GetString().Should().Be("Favorites");
        createdRow.GetProperty("members").GetArrayLength().Should().Be(0);

        var duplicate = await fixture.Host.RunAsync(
            "--json", "library", "collection", "add", "favorites");
        duplicate.Succeeded.Should().BeFalse();
        duplicate.StandardOutput.Should().Contain(LibraryCollectionErrors.Conflict);

        var emptyList = await fixture.Host.RunAsync("--json", "library", "collection", "list");
        emptyList.Succeeded.Should().BeTrue(emptyList.StandardOutput + emptyList.StandardError);
        Payload(emptyList.StandardOutput).GetProperty("collections").GetArrayLength().Should().Be(1);

        var added = await fixture.Host.RunAsync(
            "--json", "library", "collection", "member", "Favorites", "eco:main");
        added.Succeeded.Should().BeTrue(added.StandardOutput + added.StandardError);
        var addedAlias = await fixture.Host.RunAsync(
            "--json", "library", "collection", "member", "Favorites", "steam:105600");
        addedAlias.Succeeded.Should().BeTrue(addedAlias.StandardOutput + addedAlias.StandardError);
        var duplicateMember = await fixture.Host.RunAsync(
            "--json", "library", "collection", "member", "Favorites", "eco:terraria");
        duplicateMember.Succeeded.Should().BeTrue(
            duplicateMember.StandardOutput + duplicateMember.StandardError);
        var listed = Payload(duplicateMember.StandardOutput).GetProperty("collections")
            .EnumerateArray().Single();
        listed.GetProperty("members").EnumerateArray().Select(value => value.GetString())
            .Should().Equal("eco:main", "eco:terraria");

        var unknown = await fixture.Host.RunAsync(
            "--json", "library", "collection", "member", "Favorites", "eco:missing");
        unknown.Succeeded.Should().BeFalse();
        unknown.StandardOutput.Should().Contain(LibraryCollectionErrors.Invalid);

        var removed = await fixture.Host.RunAsync(
            "--json", "library", "collection", "member", "Favorites", "steam:105600", "--remove");
        removed.Succeeded.Should().BeTrue(removed.StandardOutput + removed.StandardError);
        Payload(removed.StandardOutput).GetProperty("collections").EnumerateArray().Single()
            .GetProperty("members").EnumerateArray().Select(value => value.GetString())
            .Should().Equal("eco:main");

        var noConfirm = await fixture.Host.RunAsync(
            "library", "collection", "remove", "Favorites");
        noConfirm.Succeeded.Should().BeFalse();
        noConfirm.StandardOutput.Should().Contain(LibraryCollectionErrors.Confirmation);

        var renamed = await fixture.Host.RunAsync(
            "--json", "library", "collection", "rename", "Favorites", "Pinned");
        renamed.Succeeded.Should().BeTrue(renamed.StandardOutput + renamed.StandardError);
        var renamedCollection = Payload(renamed.StandardOutput).GetProperty("collections")
            .EnumerateArray().Single();
        renamedCollection.GetProperty("name").GetString().Should().Be("Pinned");
        renamedCollection.GetProperty("members").EnumerateArray()
            .Select(value => value.GetString()).Should().Equal("eco:main");

        var renameMissing = await fixture.Host.RunAsync(
            "library", "collection", "rename", "Favorites", "Again");
        renameMissing.Succeeded.Should().BeFalse();
        renameMissing.StandardOutput.Should().Contain(LibraryCollectionErrors.NotFound);

        var delete = await fixture.Host.RunAsync(
            "--json", "library", "collection", "remove", "Pinned", "--yes");
        delete.Succeeded.Should().BeTrue(delete.StandardOutput + delete.StandardError);
        Payload(delete.StandardOutput).GetProperty("collections").GetArrayLength().Should().Be(0);

        var deleteMissing = await fixture.Host.RunAsync(
            "library", "collection", "remove", "Pinned", "--yes");
        deleteMissing.Succeeded.Should().BeFalse();
        deleteMissing.StandardOutput.Should().Contain(LibraryCollectionErrors.NotFound);
    }

    [Fact]
    public async Task ProviderCollectionsValidateResolveAliasesAndSupportRenameDelete()
    {
        await using var fixture = await StartAsync();
        fixture.Host.GameStatuses.Add(new TestGame("eco:main", "Main Game"));
        var identity = new GameExternalIdentity("store-app", "105600");
        fixture.Host.GameStatuses.Add(new TestGame("eco:terraria", "Terraria")
        {
            Source = GameCardSources.Recipe,
            Kind = "recipe",
            ExternalIdentity = identity,
        });
        fixture.Host.GameStatuses.Add(new TestGame("steam:105600", "Terraria")
        {
            Source = GameCardSources.Store,
            Kind = "store",
            ExternalIdentity = identity,
        });

        var created = await fixture.Provider.EditAsync(Edit(
            SurfaceEditKinds.CreateCollection,
            collection: "Shelf"));
        created.Catalog!.Collections.Should().ContainSingle()
            .Which.Should().BeEquivalentTo(new SurfaceCollection("Shelf", []));

        var duplicate = () => fixture.Provider.EditAsync(Edit(
            SurfaceEditKinds.CreateCollection,
            collection: "shelf"));
        var duplicateError = await duplicate.Should().ThrowAsync<SurfaceEditException>();
        duplicateError.Which.Code.Should().Be(SurfaceErrorCodes.SurfaceEditRejected);

        var added = await fixture.Provider.EditAsync(Edit(
            SurfaceEditKinds.SetMember,
            collection: "Shelf",
            itemId: "steam:105600",
            value: true));
        added.Catalog!.Collections.Single().Members.Should().Equal("eco:terraria");

        var duplicateMember = await fixture.Provider.EditAsync(Edit(
            SurfaceEditKinds.SetMember,
            collection: "Shelf",
            itemId: "eco:terraria",
            value: true));
        duplicateMember.Catalog!.Collections.Single().Members.Should().Equal("eco:terraria");

        var unknownItem = () => fixture.Provider.EditAsync(Edit(
            SurfaceEditKinds.SetMember,
            collection: "Shelf",
            itemId: "eco:unknown",
            value: true));
        (await unknownItem.Should().ThrowAsync<SurfaceEditException>()).Which.Code
            .Should().Be(SurfaceErrorCodes.SurfaceEditRejected);

        var unknownCollection = () => fixture.Provider.EditAsync(Edit(
            SurfaceEditKinds.SetMember,
            collection: "Missing",
            itemId: "eco:main",
            value: true));
        (await unknownCollection.Should().ThrowAsync<SurfaceEditException>()).Which.Code
            .Should().Be(SurfaceErrorCodes.SurfaceEditRejected);

        var unknownFavorite = () => fixture.Provider.EditAsync(Edit(
            SurfaceEditKinds.SetFavorite,
            itemId: "eco:unknown",
            value: true));
        (await unknownFavorite.Should().ThrowAsync<SurfaceEditException>()).Which.Code
            .Should().Be(SurfaceErrorCodes.SurfaceEditRejected);

        var invalidName = () => fixture.Provider.EditAsync(Edit(
            SurfaceEditKinds.RenameCollection,
            collection: "Shelf",
            newName: " "));
        (await invalidName.Should().ThrowAsync<SurfaceEditException>()).Which.Code
            .Should().Be(SurfaceErrorCodes.SurfaceInvalid);

        var renamed = await fixture.Provider.EditAsync(Edit(
            SurfaceEditKinds.RenameCollection,
            collection: "Shelf",
            newName: "Pinned"));
        renamed.Catalog!.Collections.Should().ContainSingle()
            .Which.Should().BeEquivalentTo(new SurfaceCollection("Pinned", ["eco:terraria"]));

        var invalidKind = () => fixture.Provider.EditAsync(
            new SurfaceEdit(LibrarySurfaceProvider.SurfaceId, "execute"));
        (await invalidKind.Should().ThrowAsync<SurfaceEditException>()).Which.Code
            .Should().Be(SurfaceErrorCodes.SurfaceEditUnsupported);

        var wrongSurface = () => fixture.Provider.EditAsync(
            new SurfaceEdit("other.surface", SurfaceEditKinds.DeleteCollection)
            {
                Collection = "Pinned",
            });
        (await wrongSurface.Should().ThrowAsync<SurfaceEditException>()).Which.Code
            .Should().Be(SurfaceErrorCodes.SurfaceInvalid);

        var deleted = await fixture.Provider.EditAsync(Edit(
            SurfaceEditKinds.DeleteCollection,
            collection: "Pinned"));
        deleted.Catalog!.Collections.Should().BeEmpty();

        var deleteUnknown = () => fixture.Provider.EditAsync(Edit(
            SurfaceEditKinds.DeleteCollection,
            collection: "Pinned"));
        (await deleteUnknown.Should().ThrowAsync<SurfaceEditException>()).Which.Code
            .Should().Be(SurfaceErrorCodes.SurfaceEditRejected);
    }

    [Fact]
    public async Task ImportIsAdditiveLosslessIdempotentAndRejectsAtomicFailures()
    {
        await using var fixture = await StartAsync();
        fixture.Host.GameStatuses.Add(new TestGame("eco:one", "One"));
        fixture.Host.GameStatuses.Add(new TestGame("eco:two", "Two"));
        var identity = new GameExternalIdentity("store-app", "10");
        fixture.Host.GameStatuses.Add(new TestGame("eco:merged", "Merged Winner")
        {
            Source = GameCardSources.Recipe,
            Kind = "recipe",
            ExternalIdentity = identity,
        });
        fixture.Host.GameStatuses.Add(new TestGame("steam:10", "Merged Winner")
        {
            Source = GameCardSources.Store,
            Kind = "store",
            ExternalIdentity = identity,
        });
        var overlay = new LibraryOverlayRepository(fixture.Store);

        await fixture.Provider.EditAsync(Edit(
            SurfaceEditKinds.CreateCollection,
            collection: "Existing"));
        await fixture.Provider.EditAsync(Edit(
            SurfaceEditKinds.SetMember,
            collection: "Existing",
            itemId: "eco:one",
            value: true));

        var imported = await fixture.Provider.EditAsync(new SurfaceEdit(
            LibrarySurfaceProvider.SurfaceId, SurfaceEditKinds.Import)
        {
            Favorites = ["eco:one", "eco:missing"],
            Collections =
            [
                new SurfaceCollection("Existing", ["eco:one", "eco:two", "missing:game"]),
                new SurfaceCollection("Empty", []),
                new SurfaceCollection("New", ["steam:10"]),
            ],
        });

        imported.Catalog!.Games.Single(game => game.Id == "eco:one").Favorite.Should().BeTrue();
        (await overlay.GetAsync("eco:one"))!.Favorite.Should().BeTrue();
        (await overlay.GetAsync("eco:missing"))!.Favorite.Should().BeTrue();
        var existing = imported.Catalog.Collections.Single(item => item.Name == "Existing");
        existing.Members.Should().Equal("eco:one", "eco:two", "missing:game");
        imported.Catalog.Collections.Single(item => item.Name == "Empty").Members
            .Should().BeEmpty();
        imported.Catalog.Collections.Single(item => item.Name == "New").Members
            .Should().Equal("eco:merged");
        imported.Catalog.Collections.Select(item => item.Name).Should()
            .Equal("Existing", "Empty", "New");

        var collectionsBefore = await fixture.Store.GetAsync<LibraryCollectionsDocument>(
            new EntityRef(LibraryCollectionRepository.Kind, LibraryCollectionRepository.DocumentId));
        var overlayBefore = await overlay.GetVersionAsync();
        var replayed = await fixture.Provider.EditAsync(new SurfaceEdit(
            LibrarySurfaceProvider.SurfaceId, SurfaceEditKinds.Import)
        {
            Favorites = ["eco:one", "eco:missing"],
            Collections =
            [
                new SurfaceCollection("Existing", ["eco:one", "eco:two", "missing:game"]),
                new SurfaceCollection("Empty", []),
                new SurfaceCollection("New", ["steam:10"]),
            ],
        });
        replayed.Catalog!.Collections.Select(item => item.Name).Should()
            .Equal("Existing", "Empty", "New");
        var collectionsAfter = await fixture.Store.GetAsync<LibraryCollectionsDocument>(
            new EntityRef(LibraryCollectionRepository.Kind, LibraryCollectionRepository.DocumentId));
        collectionsAfter!.Version.Should().Be(collectionsBefore!.Version);
        (await overlay.GetVersionAsync()).Should().Be(overlayBefore);

        // Validation fails before any favorite or collection write.
        var invalidImport = () => fixture.Provider.EditAsync(new SurfaceEdit(
            LibrarySurfaceProvider.SurfaceId, SurfaceEditKinds.Import)
        {
            Favorites = ["eco:two"],
            Collections =
            [
                new SurfaceCollection("Valid", []),
                new SurfaceCollection("valid", []),
            ],
        });
        (await invalidImport.Should().ThrowAsync<SurfaceEditException>()).Which.Code
            .Should().Be(SurfaceErrorCodes.SurfaceEditRejected);
        ((await overlay.GetAsync("eco:two"))?.Favorite ?? false).Should().BeFalse();
        (await fixture.Provider.ReadAsync()).Catalog!.Collections.Select(item => item.Name)
            .Should().Equal("Existing", "Empty", "New");

        var invalidMember = () => fixture.Provider.EditAsync(new SurfaceEdit(
            LibrarySurfaceProvider.SurfaceId, SurfaceEditKinds.Import)
        {
            Favorites = ["eco:two"],
            Collections = [new SurfaceCollection("Broken", ["bad value"])],
        });
        (await invalidMember.Should().ThrowAsync<SurfaceEditException>()).Which.Code
            .Should().Be(SurfaceErrorCodes.SurfaceEditRejected);
        ((await overlay.GetAsync("eco:two"))?.Favorite ?? false).Should().BeFalse();
        (await fixture.Provider.ReadAsync()).Catalog!.Collections.Select(item => item.Name)
            .Should().Equal("Existing", "Empty", "New");

        // A favorite key preserved while the game was missing applies once that game arrives.
        fixture.Host.GameStatuses.Add(new TestGame("eco:missing", "Missing Game"));
        var appeared = await fixture.Provider.ReadAsync();
        appeared.Catalog!.Games.Single(game => game.Id == "eco:missing")
            .Favorite.Should().BeTrue();
    }

    [Fact]
    public async Task CollectionsPersistAcrossStoreInstancesIncludingEmptyOnes()
    {
        var root = Path.Combine(
            Path.GetTempPath(), "re-library-tests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(root);
        var database = Path.Combine(root, "product.db");
        try
        {
            var store1 = new SqliteAppStore(database);
            await using (var first = await StartAsync(store1))
            {
                first.Host.GameStatuses.Add(new TestGame("eco:main", "Main Game"));
                (await first.Host.RunAsync(
                    "library", "collection", "add", "Empty"))
                    .Succeeded.Should().BeTrue();
                (await first.Host.RunAsync(
                    "library", "collection", "add", "Mixed"))
                    .Succeeded.Should().BeTrue();
                (await first.Host.RunAsync(
                    "library", "collection", "member", "Mixed", "eco:main"))
                    .Succeeded.Should().BeTrue();
            }

            var store2 = new SqliteAppStore(database);
            await using (var second = await StartAsync(store2))
            {
                second.Host.GameStatuses.Add(new TestGame("eco:main", "Main Game"));
                var surface = await second.Provider.ReadAsync();
                surface.Catalog!.Collections.Select(item => item.Name)
                    .Should().Equal("Empty", "Mixed");
                surface.Catalog.Collections.Single(item => item.Name == "Empty").Members
                    .Should().BeEmpty();
                surface.Catalog.Collections.Single(item => item.Name == "Mixed").Members
                    .Should().Equal("eco:main");

                await second.Provider.EditAsync(Edit(
                    SurfaceEditKinds.RenameCollection,
                    collection: "Mixed",
                    newName: "Renamed"));
            }

            var store3 = new SqliteAppStore(database);
            await using (var third = await StartAsync(store3))
            {
                third.Host.GameStatuses.Add(new TestGame("eco:main", "Main Game"));
                var list = await third.Host.RunAsync(
                    "--json", "library", "collection", "list");
                list.Succeeded.Should().BeTrue(list.StandardOutput + list.StandardError);
                var names = Payload(list.StandardOutput).GetProperty("collections")
                    .EnumerateArray().Select(item => item.GetProperty("name").GetString())
                    .ToArray();
                names.Should().Equal("Empty", "Renamed");

                var removed = await third.Host.RunAsync(
                    "--json", "library", "collection", "remove", "Empty", "--yes");
                removed.Succeeded.Should().BeTrue(removed.StandardOutput + removed.StandardError);
            }
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    private static SurfaceEdit Edit(
        string kind,
        string? collection = null,
        string? itemId = null,
        string? newName = null,
        bool? value = null) =>
        new(LibrarySurfaceProvider.SurfaceId, kind)
        {
            Collection = collection,
            ItemId = itemId,
            NewName = newName,
            Value = value,
        };

    private static JsonElement Payload(string output)
    {
        using var document = JsonDocument.Parse(output.Trim());
        return document.RootElement.GetProperty("data").Clone();
    }

    private static async Task<Fixture> StartAsync(
        IStore? store = null,
        IReadOnlyDictionary<string, string>? configuration = null,
        IReadOnlyList<string>? settings = null)
    {
        store ??= new InMemoryStore();
        var services = new ModuleServices();
        services.Provide<IStore>(store!);
        var surfaces = new ModuleSurfaceRegistry();
        services.Provide<IModuleSurfaceRegistry>(surfaces);
        var host = await ModuleTestHost.StartAsync(
            new LibraryModule(),
            new ModuleTestHostOptions
            {
                Services = services,
                Configuration = configuration
                    ?? new Dictionary<string, string>(StringComparer.Ordinal),
                Settings = settings ?? [],
            });
        var registration = surfaces.Snapshot()
            .Should().ContainSingle(entry => entry.Provider is LibrarySurfaceProvider)
            .Which;
        return new Fixture(
            host, store, surfaces, (LibrarySurfaceProvider)registration.Provider);
    }

    private sealed record Fixture(
        ModuleTestHost Host,
        IStore Store,
        ModuleSurfaceRegistry Surfaces,
        LibrarySurfaceProvider Provider) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Host.DisposeAsync();
    }

    private sealed class TestGame(string id, string name) : IGameStatus
    {
        public string Id { get; } = id;

        public string DisplayName { get; } = name;

        public string? Source { get; init; }

        public string? Kind { get; init; }

        public string? OwningStore { get; init; }

        public GameExternalIdentity? ExternalIdentity { get; init; }

        public ImageRef? Image { get; init; }

        public GameBranding? Branding { get; init; }

        public bool HiddenFact { get; init; }

        public Task<GameStatus> InspectAsync(CancellationToken ct = default) =>
            Task.FromResult(new GameStatus(
                Id,
                DisplayName,
                Ready: true,
                Summary: "Ready to play",
                Steps: [new ReadinessStep("Ready", true, null)])
            {
                Image = Image,
                Branding = Branding,
                Source = Source ?? GameCardSources.Module,
                Kind = Kind ?? "module",
                OwningStore = OwningStore,
                ExternalIdentity = ExternalIdentity,
                InstallState = LauncherGameInstallState.Installed,
                Facts = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["source"] = Source ?? GameCardSources.Module,
                    ["kind"] = Kind ?? "module",
                    ["hidden"] = HiddenFact ? "true" : "false",
                    ["artwork"] = Image?.Source ?? "",
                },
            });
    }
}

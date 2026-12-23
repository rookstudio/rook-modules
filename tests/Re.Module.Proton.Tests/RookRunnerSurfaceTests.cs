using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Re.Module.Proton.Compatibility;
using Re.Module.Sdk;
using Re.Product;
using Re.Testing;

namespace Re.Module.Proton.Tests;

public sealed class RookRunnerSurfaceTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "re-proton-rook-surface-tests",
        Guid.NewGuid().ToString("n"));

    public RookRunnerSurfaceTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public async Task ReadMapsCatalogProvidersTitlesReleaseTagsAndExcludesLuxtorpeda()
    {
        var runners = Path.Combine(_root, "runners");
        var cache = Path.Combine(_root, "cache");
        var options = Options(catalog: null, runners, cache);
        var surface = new RookRunnerSurface(new InMemoryStore(), new StubRecipes(), options);

        var sections = await surface.ReadAsync(CancellationToken.None);

        sections.Select(section => section.Id).Should().Equal(
            "proton.rook.tools",
            "proton.rook.offers",
            "proton.games.rook");
        sections[0].Items.Should().BeEmpty();
        sections[2].Items.Should().BeEmpty();

        var offers = sections[1].Items;
        offers.Should().NotBeEmpty();
        offers.Should().OnlyContain(item =>
            item.Id.StartsWith("proton.rook.offer.", StringComparison.Ordinal)
            && item.Package != null);
        offers.Select(item => item.Id).Should().OnlyHaveUniqueItems();
        offers.Select(item => item.Title).Should().OnlyHaveUniqueItems();
        offers.Select(item => item.Package!.Revision).Should().OnlyContain(
            revision => revision.Length == 128
                && revision.All(char.IsAsciiHexDigitLower));
        offers.Should().NotContain(item => item.Id.Contains("luxtorpeda", StringComparison.Ordinal));
        offers.Should().OnlyContain(item =>
            item.Package!.Target == "Rook"
            && item.Package!.CanRemove == false
            && item.Package!.UpdateFrom == null
            && !string.IsNullOrEmpty(item.Package!.ReleaseTag));

        var wine = offers.Where(item => item.Package!.Provider == "wine").ToArray();
        wine.Length.Should().BeGreaterThanOrEqualTo(4);
        wine.Should().OnlyContain(item => item.Subtitle!.Contains("wine", StringComparison.Ordinal));
        wine.Select(item => item.Title).Should().OnlyHaveUniqueItems();
        wine.Should().Contain(item =>
            item.Title == "Wine Proton " + item.Package!.Version
            && !string.IsNullOrEmpty(item.Package!.ReleaseTag)
            && !item.Package!.ReleaseTag!.Contains('/')
            && !item.Package!.ReleaseTag!.Contains(':'));
        wine.Should().Contain(item =>
            item.Title == "Wine Staging " + item.Package!.Version
            && !item.Title.StartsWith("Wine Staging TkG ", StringComparison.Ordinal)
            && !string.IsNullOrEmpty(item.Package!.ReleaseTag));
        wine.Should().Contain(item =>
            item.Title == "Wine Staging TkG " + item.Package!.Version
            && !string.IsNullOrEmpty(item.Package!.ReleaseTag));
        wine.Should().Contain(item =>
            item.Title == "Wine Vanilla " + item.Package!.Version
            && !string.IsNullOrEmpty(item.Package!.ReleaseTag));

        var geOffers = offers.Where(item => item.Package!.Provider == "proton-ge").ToArray();
        geOffers.Should().NotBeEmpty();
        var ge = geOffers[0];
        ge.Title.Should().StartWith("GE-Proton ");
        ge.Package!.Version.Should().StartWith("GE-Proton");
        ge.Package!.ReleaseTag.Should().Be(ge.Package!.Version);
        ge.Package!.Channel.Should().Be("stable");
        ge.Package!.Target.Should().Be("Rook");
        ge.Title.Should().Be(
            "GE-Proton " + ge.Package!.Version["GE-Proton".Length..].TrimStart('-', ' '));

        var cachyos = offers.Where(item => item.Package!.Provider == "proton-cachyos").ToArray();
        cachyos.Should().NotBeEmpty();
        cachyos.Should().Contain(item => item.Package!.Channel == "stable");
        cachyos.Should().Contain(item =>
            item.Package!.Channel == "preview"
            && item.Package!.ReleaseTag!.EndsWith("-nightly"));
        cachyos.Should().OnlyContain(item => item.Title.StartsWith("Proton-CachyOS ", StringComparison.Ordinal));
        offers.Should().ContainSingle(item =>
            item.Package!.Provider == "proton-em"
            && item.Package!.ReleaseTag == item.Package!.Version
            && item.Title.StartsWith("Proton-EM ", StringComparison.Ordinal));

        var visible = VisibleText(sections);
        visible.Should().NotContain(_root)
            .And.NotContain("https://")
            .And.NotContain("file://");
    }

    [Fact]
    public async Task InstalledRunnersOfferSideBySideUpdatesAndRecipeUsage()
    {
        var runners = Path.Combine(_root, "runners");
        var cache = Path.Combine(_root, "cache");
        var catalog = Path.Combine(_root, "runner-catalog.json");
        var hashes = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["wine-proton-11.0-4"] = new('1', 64),
            ["wine-proton-11.0-3"] = new('2', 64),
            ["wine-staging-12.0-rc2"] = new('3', 64),
        };
        WriteCatalog(
            catalog,
            Entry(
                "wine-proton-11.0-4",
                "wine",
                "11.0-4",
                "https://github.com/Kron4ek/Wine-Builds/releases/download/proton-11.0-4/wine-proton-11.0-4-amd64.tar.xz",
                hashes["wine-proton-11.0-4"]),
            Entry(
                "wine-proton-11.0-3",
                "wine",
                "11.0-3",
                "https://github.com/Kron4ek/Wine-Builds/releases/download/proton-11.0-3/wine-proton-11.0-3-amd64.tar.xz",
                hashes["wine-proton-11.0-3"]),
            Entry(
                "wine-staging-12.0-rc2",
                "wine",
                "12.0-rc2",
                "https://github.com/Kron4ek/Wine-Builds/releases/download/12.0-rc2/wine-12.0-rc2-staging-amd64.tar.xz",
                hashes["wine-staging-12.0-rc2"]));
        var store = new InMemoryStore();
        await SeedRunnerAsync(
            store,
            runners,
            "wine-proton-11.0-3",
            "11.0-3",
            "wine",
            "https://github.com/Kron4ek/Wine-Builds/releases/download/proton-11.0-3/wine-proton-11.0-3-amd64.tar.xz",
            hashes["wine-proton-11.0-3"],
            100);
        var recipes = new StubRecipes
        {
            Games =
            [
                Game(
                    "skyrim",
                    "Skyrim",
                    Profile("default", "wine-proton-11.0-3", "Default")),
                Game(
                    "fallout",
                    "Fallout",
                    Profile("default", null, "Default")),
                Game(
                    "multi",
                    "Multi",
                    Profile("default", "wine-proton-11.0-3", "Default"),
                    Profile("native", null, "Native", isDefault: false)),
            ],
        };
        var surface = new RookRunnerSurface(store, recipes, Options(catalog, runners, cache));

        var sections = await surface.ReadAsync(CancellationToken.None);

        var tools = sections.Single(section => section.Id == "proton.rook.tools").Items;
        var tool = tools.Should().ContainSingle().Which;
        tool.Id.Should().Be("proton.rook.tool.wine-proton-11.0-3");
        tool.Title.Should().Be("Wine Proton 11.0-3");
        tool.Subtitle.Should().Contain("Rook")
            .And.Contain("wine")
            .And.Contain("11.0-3")
            .And.Contain("in use by 2 games");
        tool.GameId.Should().BeNull();
        tool.Package!.Should().NotBeNull();
        tool.Package!.Installed.Should().BeTrue();
        tool.Package!.Target.Should().Be("Rook");
        tool.Package!.CanRemove.Should().BeFalse();
        tool.Package!.Provider.Should().Be("wine");
        tool.Package!.Channel.Should().Be("stable");
        tool.Package!.Version.Should().Be("11.0-3");
        tool.Package!.Bytes.Should().Be(100);
        tool.Package!.ReleaseTag.Should().Be("proton-11.0-3");

        var offers = sections.Single(section => section.Id == "proton.rook.offers").Items;
        var installedOffer = offers.Should().ContainSingle(item =>
            item.Id == "proton.rook.offer.wine-proton-11.0-3").Which;
        installedOffer.Package!.Installed.Should().BeTrue();
        installedOffer.Package!.UpdateFrom.Should().BeNull();
        installedOffer.Package!.CanRemove.Should().BeFalse();

        var update = offers.Should().ContainSingle(item =>
            item.Id == "proton.rook.offer.wine-proton-11.0-4").Which;
        update.Title.Should().Be("Wine Proton 11.0-4");
        update.Subtitle.Should().Contain("updates 11.0-3");
        update.Package!.Installed.Should().BeFalse();
        update.Package!.Compatible.Should().BeTrue();
        update.Package!.UpdateFrom.Should().Be("11.0-3");
        update.Package!.Target.Should().Be("Rook");
        update.Package!.ReleaseTag.Should().Be("proton-11.0-4");

        var staging = offers.Should().ContainSingle(item =>
            item.Id == "proton.rook.offer.wine-staging-12.0-rc2").Which;
        staging.Title.Should().Be("Wine Staging 12.0-rc2");
        staging.Package!.Channel.Should().Be("preview");
        staging.Package!.Installed.Should().BeFalse();
        staging.Package!.UpdateFrom.Should().BeNull();

        var games = sections.Single(section => section.Id == "proton.games.rook").Items;
        games.Should().HaveCount(4);
        games.Should().OnlyContain(item => item.GameId == null);
        games.Should().OnlyContain(item => item.Id.StartsWith("proton.rook.game.", StringComparison.Ordinal));
        games.Select(item => item.Id).Should().OnlyHaveUniqueItems();
        games.Should().ContainSingle(item =>
            item.Title == "Skyrim"
            && item.Subtitle == "Wine Proton 11.0-3"
            && item.RelatedItemId == tool.Id);
        games.Should().ContainSingle(item =>
            item.Title == "Fallout"
            && item.Subtitle == "Default"
            && item.RelatedItemId == null);
        games.Where(item => item.Title == "Multi").Should().HaveCount(2);
        games.Should().Contain(item =>
            item.Title == "Multi"
            && item.Subtitle == "Default · Wine Proton 11.0-3"
            && item.RelatedItemId == tool.Id);
        games.Should().Contain(item =>
            item.Title == "Multi"
            && item.Subtitle == "Native · Default"
            && item.RelatedItemId == null);

        var visibleIds = sections.SelectMany(section => section.Items).Select(item => item.Id).ToArray();
        visibleIds.Should().OnlyHaveUniqueItems();
        visibleIds.Should().OnlyContain(id => id.StartsWith("proton.rook.", StringComparison.Ordinal));
        VisibleText(sections).Should().NotContain(_root);
    }

    [Fact]
    public async Task InstallAndRemoveRoundTripThroughValidatedRevisions()
    {
        var runners = Path.Combine(_root, "runners");
        var cache = Path.Combine(_root, "cache");
        var archive = Path.Combine(_root, "rook-test-wine.tar.gz");
        WriteRunnerArchive(archive, wine: true, "wine-test");
        var hash = Sha256(archive);
        var size = new FileInfo(archive).Length;
        var url = new Uri(archive).AbsoluteUri;
        var catalog = Path.Combine(_root, "runner-catalog.json");
        WriteCatalog(
            catalog,
            Entry("rook-test-wine", "wine", "1.0", url, hash, bytes: size));
        var store = new InMemoryStore();
        var surface = new RookRunnerSurface(store, new StubRecipes(), Options(catalog, runners, cache));

        var first = await surface.ReadAsync(CancellationToken.None);
        var offer = first.Single(section => section.Id == "proton.rook.offers").Items
            .Should().ContainSingle().Which;
        offer.Id.Should().Be("proton.rook.offer.rook-test-wine");
        offer.Title.Should().Be("rook-test-wine");
        offer.Package!.Should().NotBeNull();
        var offerRevision = offer.Package!.Revision;
        offer.Package!.Provider.Should().Be("custom");
        offer.Package!.Target.Should().Be("Rook");
        offer.Package!.Installed.Should().BeFalse();
        offer.Package!.ReleaseTag.Should().BeNull();

        Func<Task> malformed = () => surface.InstallAsync(
            offer.Id, offerRevision.ToUpperInvariant(), _ => { }, CancellationToken.None);
        var malformedRefusal = await malformed.Should().ThrowAsync<SurfaceEditException>();
        malformedRefusal.Which.Code.Should().Be("surface.install-stale");

        Func<Task> unknown = () => surface.InstallAsync(
            "proton.rook.offer.missing", offerRevision, _ => { }, CancellationToken.None);
        var unknownRefusal = await unknown.Should().ThrowAsync<SurfaceEditException>();
        unknownRefusal.Which.Code.Should().Be("surface.item-not-found");

        Func<Task> cross = () => surface.InstallAsync(
            "proton.rook.tool.rook-test-wine", offerRevision, _ => { }, CancellationToken.None);
        var crossRefusal = await cross.Should().ThrowAsync<SurfaceEditException>();
        crossRefusal.Which.Code.Should().Be("surface.item-not-found");

        var stages = new List<string>();
        await surface.InstallAsync(offer.Id, offerRevision, stages.Add, CancellationToken.None);

        stages.Should().ContainInOrder(
            "Validating offer",
            "Checking destination",
            "Downloading and verifying archive",
            "Recording managed runner",
            "Completed");
        stages.Should().OnlyContain(stage => !stage.Contains(_root, StringComparison.Ordinal));
        var destination = Path.Combine(runners, "rook-test-wine");
        Directory.Exists(destination).Should().BeTrue();
        File.Exists(Path.Combine(destination, "bin", "wine")).Should().BeTrue();
        var marker = Path.Combine(destination, "keep.txt");
        File.WriteAllText(marker, "keep");

        var installedSurface = await surface.ReadAsync(CancellationToken.None);
        var tool = installedSurface.Single(section => section.Id == "proton.rook.tools").Items
            .Should().ContainSingle().Which;
        tool.Id.Should().Be("proton.rook.tool.rook-test-wine");
        tool.Title.Should().Be("rook-test-wine");
        tool.Subtitle.Should().Contain("Rook")
            .And.Contain("wine")
            .And.Contain("1.0");
        tool.Package!.Should().NotBeNull();
        tool.Package!.Installed.Should().BeTrue();
        tool.Package!.Target.Should().Be("Rook");
        tool.Package!.CanRemove.Should().BeTrue();
        tool.Package!.Provider.Should().Be("custom");
        tool.Package!.Version.Should().Be("1.0");
        tool.Package!.Revision.Should().NotBe(offerRevision);
        var toolRevision = tool.Package!.Revision;
        var installedOffer = installedSurface.Single(section => section.Id == "proton.rook.offers").Items
            .Should().ContainSingle().Which;
        installedOffer.Package!.Installed.Should().BeTrue();
        installedOffer.Package!.UpdateFrom.Should().BeNull();

        var retryStages = new List<string>();
        Func<Task> again = () => surface.InstallAsync(
            offer.Id, offerRevision, retryStages.Add, CancellationToken.None);
        var installedRefusal = await again.Should().ThrowAsync<SurfaceEditException>();
        installedRefusal.Which.Code.Should().Be("surface.install-installed");
        retryStages.Should().NotContain("Downloading and verifying archive");
        File.ReadAllText(marker).Should().Be("keep");

        var removeStages = new List<string>();
        Func<Task> staleRemove = () => surface.RemoveAsync(
            tool.Id, offerRevision, removeStages.Add, CancellationToken.None);
        var staleRefusal = await staleRemove.Should().ThrowAsync<SurfaceEditException>();
        staleRefusal.Which.Code.Should().Be("surface.remove-stale");
        Directory.Exists(destination).Should().BeTrue();

        Func<Task> offerRemove = () => surface.RemoveAsync(
            offer.Id, toolRevision, removeStages.Add, CancellationToken.None);
        var offerRefusal = await offerRemove.Should().ThrowAsync<SurfaceEditException>();
        offerRefusal.Which.Code.Should().Be("surface.item-not-found");

        await surface.RemoveAsync(tool.Id, toolRevision, removeStages.Add, CancellationToken.None);

        removeStages.Should().ContainInOrder(
            "Validating runner",
            "Checking usage",
            "Removing runner",
            "Completed");
        removeStages.Should().OnlyContain(stage => !stage.Contains(_root, StringComparison.Ordinal));
        Directory.Exists(destination).Should().BeFalse();
        var afterRemove = await surface.ReadAsync(CancellationToken.None);
        afterRemove.Single(section => section.Id == "proton.rook.tools").Items.Should().BeEmpty();
        var reopened = afterRemove.Single(section => section.Id == "proton.rook.offers").Items
            .Should().ContainSingle().Which;
        reopened.Package!.Installed.Should().BeFalse();
        reopened.Package!.UpdateFrom.Should().BeNull();

        Func<Task> gone = () => surface.RemoveAsync(
            tool.Id, toolRevision, _ => { }, CancellationToken.None);
        var goneRefusal = await gone.Should().ThrowAsync<SurfaceEditException>();
        goneRefusal.Which.Code.Should().Be("surface.item-not-found");
    }

    [Fact]
    public async Task ExistingSameIdDirectoryAndChecksumFailuresRefuseSafely()
    {
        var runners = Path.Combine(_root, "runners");
        var cache = Path.Combine(_root, "cache");
        var archive = Path.Combine(_root, "catalog-wine.tar.gz");
        WriteRunnerArchive(archive, wine: true, "wine-old");
        var hash = Sha256(archive);
        var size = new FileInfo(archive).Length;
        var url = new Uri(archive).AbsoluteUri;
        var catalog = Path.Combine(_root, "runner-catalog.json");
        WriteCatalog(
            catalog,
            Entry("catalog-wine", "wine", "1.0", url, hash, bytes: size),
            Entry(
                "bad-checksum",
                "wine",
                "1.0",
                url,
                new string('0', 64),
                bytes: size));
        var store = new InMemoryStore();
        await SeedRunnerAsync(
            store,
            runners,
            "catalog-wine",
            "0.9",
            "wine",
            url,
            new string('a', 64),
            size);
        var surface = new RookRunnerSurface(store, new StubRecipes(), Options(catalog, runners, cache));

        var withExisting = await surface.ReadAsync(CancellationToken.None);
        var existingTool = withExisting.Single(section => section.Id == "proton.rook.tools").Items
            .Should().ContainSingle().Which;
        existingTool.Package!.Version.Should().Be("0.9");
        var occupiedOffer = withExisting.Single(section => section.Id == "proton.rook.offers").Items
            .Should().ContainSingle(item => item.Id == "proton.rook.offer.catalog-wine").Which;
        occupiedOffer.Package!.Installed.Should().BeTrue(
            "the same runner id is already occupied and installation never replaces it");
        occupiedOffer.Package!.UpdateFrom.Should().BeNull();
        occupiedOffer.Package!.Compatible.Should().BeTrue();

        var stages = new List<string>();
        Func<Task> blocked = () => surface.InstallAsync(
            occupiedOffer.Id,
            occupiedOffer.Package!.Revision,
            stages.Add,
            CancellationToken.None);
        var blockedRefusal = await blocked.Should().ThrowAsync<SurfaceEditException>();
        blockedRefusal.Which.Code.Should().Be("surface.install-installed");
        stages.Should().NotContain("Downloading and verifying archive");
        File.Exists(Path.Combine(runners, "catalog-wine", "bin", "wine")).Should().BeTrue();

        var repository = new ManagedRunnerRepository(store);
        (await repository.DeleteAsync("catalog-wine")).Should().BeTrue();
        var marker = Path.Combine(runners, "catalog-wine", "marker.txt");
        File.WriteAllText(marker, "keep");
        var unowned = await surface.ReadAsync(CancellationToken.None);
        var unownedOffer = unowned.Single(section => section.Id == "proton.rook.offers").Items
            .Should().ContainSingle(item => item.Id == "proton.rook.offer.catalog-wine").Which;
        unownedOffer.Package!.Installed.Should().BeFalse();
        var destinationStages = new List<string>();
        Func<Task> destination = () => surface.InstallAsync(
            unownedOffer.Id,
            unownedOffer.Package!.Revision,
            destinationStages.Add,
            CancellationToken.None);
        var destinationRefusal = await destination.Should().ThrowAsync<SurfaceEditException>();
        destinationRefusal.Which.Code.Should().Be("surface.install-rejected");
        destinationRefusal.Which.Message.Should().Contain("already exists");
        destinationStages.Should().NotContain("Downloading and verifying archive");
        File.ReadAllText(marker).Should().Be("keep");

        var badOffer = unowned.Single(section => section.Id == "proton.rook.offers").Items
            .Should().ContainSingle(item => item.Id == "proton.rook.offer.bad-checksum").Which;
        var checksumStages = new List<string>();
        Func<Task> checksum = () => surface.InstallAsync(
            badOffer.Id,
            badOffer.Package!.Revision,
            checksumStages.Add,
            CancellationToken.None);
        var checksumRefusal = await checksum.Should().ThrowAsync<SurfaceEditException>();
        checksumRefusal.Which.Code.Should().Be("surface.install-rejected");
        checksumRefusal.Which.Message.Should().Contain("checksum");
        Directory.Exists(Path.Combine(runners, "bad-checksum")).Should().BeFalse();
        (await repository.GetAsync("bad-checksum")).Should().BeNull();
        checksumStages.Should().OnlyContain(stage => !stage.Contains(_root, StringComparison.Ordinal));

        Func<Task> traversal = () => surface.InstallAsync(
            "proton.rook.offer.../../escape",
            badOffer.Package!.Revision,
            _ => { },
            CancellationToken.None);
        var traversalRefusal = await traversal.Should().ThrowAsync<SurfaceEditException>();
        traversalRefusal.Which.Code.Should().Be("surface.item-not-found");
        Directory.Exists(Path.Combine(_root, "escape")).Should().BeFalse();
    }

    [Fact]
    public async Task RemoveRefusesInUseRunnersAndForeignRoots()
    {
        var runners = Path.Combine(_root, "runners");
        var cache = Path.Combine(_root, "cache");
        var catalog = Path.Combine(_root, "runner-catalog.json");
        WriteCatalog(
            catalog,
            Entry(
                "custom-runner",
                "wine",
                "1.0",
                "https://example.invalid/releases/download/v1/custom-runner.tar.gz",
                new('4', 64)));
        var store = new InMemoryStore();
        await SeedRunnerAsync(
            store,
            runners,
            "custom-runner",
            "1.0",
            "wine",
            "https://example.invalid/releases/download/v1/custom-runner.tar.gz",
            new('4', 64),
            1);
        await SeedRunnerAsync(
            store,
            _root,
            "foreign-runner",
            "1.0",
            "wine",
            "https://example.invalid/releases/download/v1/foreign-runner.tar.gz",
            new('5', 64),
            1);
        var recipes = new StubRecipes
        {
            Games =
            [
                Game(
                    "game",
                    "Game",
                    Profile("default", "custom-runner", "Default")),
            ],
        };
        var surface = new RookRunnerSurface(store, recipes, Options(catalog, runners, cache));

        var sections = await surface.ReadAsync(CancellationToken.None);
        var tools = sections.Single(section => section.Id == "proton.rook.tools").Items;
        var owned = tools.Should().ContainSingle(item =>
            item.Id == "proton.rook.tool.custom-runner").Which;
        owned.Package!.CanRemove.Should().BeFalse();
        owned.Subtitle.Should().Contain("in use by 1 game");
        var foreign = tools.Should().ContainSingle(item =>
            item.Id == "proton.rook.tool.foreign-runner").Which;
        foreign.Package!.Installed.Should().BeTrue();
        foreign.Package!.CanRemove.Should().BeFalse();

        var foreignRoot = Path.Combine(_root, "foreign-runner");
        var foreignMarker = Path.Combine(foreignRoot, "bin", "wine");
        Func<Task> foreignRemove = () => surface.RemoveAsync(
            foreign.Id,
            foreign.Package!.Revision,
            _ => { },
            CancellationToken.None);
        var foreignRefusal = await foreignRemove.Should().ThrowAsync<SurfaceEditException>();
        foreignRefusal.Which.Code.Should().Be("surface.remove-rejected");
        foreignRefusal.Which.Message.Should().NotContain(_root);
        Directory.Exists(foreignRoot).Should().BeTrue();
        File.Exists(foreignMarker).Should().BeTrue();

        var inUseStages = new List<string>();
        Func<Task> inUse = () => surface.RemoveAsync(
            owned.Id,
            owned.Package!.Revision,
            inUseStages.Add,
            CancellationToken.None);
        var inUseRefusal = await inUse.Should().ThrowAsync<SurfaceEditException>();
        inUseRefusal.Which.Code.Should().Be("surface.remove-in-use");
        inUseStages.Should().NotContain("Removing runner");
        Directory.Exists(Path.Combine(runners, "custom-runner")).Should().BeTrue();

        recipes.Games = [];
        var unused = await surface.ReadAsync(CancellationToken.None);
        var unusedTool = unused.Single(section => section.Id == "proton.rook.tools").Items
            .Should().ContainSingle(item => item.Id == "proton.rook.tool.custom-runner").Which;
        unusedTool.Package!.CanRemove.Should().BeTrue();
        await surface.RemoveAsync(
            unusedTool.Id,
            unusedTool.Package!.Revision,
            _ => { },
            CancellationToken.None);
        Directory.Exists(Path.Combine(runners, "custom-runner")).Should().BeFalse();
        var refreshed = await surface.ReadAsync(CancellationToken.None);
        refreshed.Single(section => section.Id == "proton.rook.tools").Items
            .Should().ContainSingle(item => item.Id == "proton.rook.tool.foreign-runner");
    }

    [Fact]
    public async Task BrokenCatalogAndRecipeFailureKeepOtherSectionsReadable()
    {
        var runners = Path.Combine(_root, "runners");
        var cache = Path.Combine(_root, "cache");
        var catalog = Path.Combine(_root, "broken-catalog.json");
        File.WriteAllText(catalog, "{not-json");
        var store = new InMemoryStore();
        var geUrl =
            "https://github.com/GloriousEggroll/proton-ge-custom/releases/download/GE-Proton11-18/GE-Proton11-18-x86_64.tar.gz";
        await SeedRunnerAsync(
            store,
            runners,
            "proton-ge-11-18",
            "GE-Proton11-18",
            "proton",
            geUrl,
            new('6', 64),
            10);
        var recipes = new StubRecipes
        {
            Games =
            [
                Game(
                    "game",
                    "Game",
                    Profile("default", "proton-ge-11-18", "Default")),
            ],
        };
        var surface = new RookRunnerSurface(store, recipes, Options(catalog, runners, cache));

        var sections = await surface.ReadAsync(CancellationToken.None);

        sections.Select(section => section.Id).Should().Equal(
            "proton.rook.tools",
            "proton.rook.offers",
            "proton.games.rook");
        var tool = sections[0].Items.Should().ContainSingle().Which;
        tool.Title.Should().Be("GE-Proton 11-18");
        tool.Package!.Provider.Should().Be("proton-ge");
        tool.Package!.ReleaseTag.Should().Be("GE-Proton11-18");
        tool.Package!.CanRemove.Should().BeFalse();
        var notice = sections[1].Items.Should().ContainSingle().Which;
        notice.Id.Should().Be("proton.rook.offers-unavailable");
        notice.Package!.Should().BeNull();
        notice.Subtitle.Should().Contain("could not be read");
        var game = sections[2].Items.Should().ContainSingle().Which;
        game.Title.Should().Be("Game");
        game.RelatedItemId.Should().Be(tool.Id);
        game.Subtitle.Should().Be("GE-Proton 11-18");

        var brokenRecipes = new RookRunnerSurface(
            store,
            new ThrowingRecipes(),
            Options(catalog, runners, cache));
        var stillReadable = await brokenRecipes.ReadAsync(CancellationToken.None);
        stillReadable.Should().HaveCount(3);
        stillReadable[0].Items.Should().ContainSingle();
        stillReadable[1].Items.Should().ContainSingle();
        stillReadable[2].Items.Should().BeEmpty();
    }

    [Fact]
    public async Task ReadDegradesWhenRunnerSettingsAreUndeclared()
    {
        var options = new ModuleOptions(
            false,
            null,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["RELIB_STEAM_ROOT"] = _root,
            }).WithSettings(["RELIB_STEAM_ROOT"]);
        var surface = new RookRunnerSurface(new InMemoryStore(), new StubRecipes(), options);

        var sections = await surface.ReadAsync(CancellationToken.None);

        sections.Select(section => section.Id).Should().Equal(
            "proton.rook.tools",
            "proton.rook.offers",
            "proton.games.rook");
        sections[0].Items.Should().BeEmpty();
        var notice = sections[1].Items.Should().ContainSingle().Which;
        notice.Package!.Should().BeNull();
        notice.Id.Should().Be("proton.rook.offers-unavailable");
        sections[2].Items.Should().BeEmpty();
    }

    private ModuleOptions Options(string? catalog, string runners, string cache)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["RL_RUNNERS_ROOT"] = runners,
            ["RL_RUNNERS_CACHE"] = cache,
        };
        if (catalog is not null)
            values["RL_RUNNERS_CATALOG"] = catalog;
        return new ModuleOptions(false, null, values)
            .WithSettings(["RL_RUNNERS_ROOT", "RL_RUNNERS_CACHE", "RL_RUNNERS_CATALOG"]);
    }

    private static object Entry(
        string id,
        string kind,
        string version,
        string url,
        string hash,
        string algorithm = "sha256",
        long bytes = 123) =>
        new
        {
            id,
            kind,
            version,
            url,
            hash,
            hashAlgorithm = algorithm,
            bytes,
        };

    private static void WriteCatalog(string path, params object[] entries) =>
        File.WriteAllText(
            path,
            JsonSerializer.Serialize(new { schemaVersion = 1, entries }));

    private static void WriteRunnerArchive(string path, bool wine, string folder)
    {
        using var file = File.Create(path);
        using var gzip = new GZipStream(file, CompressionLevel.Fastest);
        using var tar = new TarWriter(gzip, TarEntryFormat.Pax);
        if (wine)
            WriteEntry(tar, $"{folder}/bin/wine", "#!/bin/sh\nexit 0\n");
        else
            WriteEntry(tar, $"{folder}/proton", "#!/bin/sh\nexit 0\n");
    }

    private static void WriteEntry(TarWriter tar, string name, string content)
    {
        var bytes = Encoding.UTF8.GetBytes(content);
        tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name)
        {
            DataStream = new MemoryStream(bytes),
        });
    }

    private static string Sha256(string path) =>
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();

    private static async Task SeedRunnerAsync(
        InMemoryStore store,
        string runnersRoot,
        string id,
        string version,
        string kind,
        string sourceUrl,
        string hash,
        long bytes)
    {
        var root = Path.Combine(runnersRoot, id);
        var executable = Path.Combine(root, kind == "wine" ? "bin" : "", kind == "wine" ? "wine" : "proton");
        Directory.CreateDirectory(Path.GetDirectoryName(executable)!);
        File.WriteAllText(executable, "#!/bin/sh\nexit 0\n");
        var repository = new ManagedRunnerRepository(store);
        (await repository.TryAddAsync(new ManagedRunner(
            id,
            kind,
            version,
            root,
            executable,
            sourceUrl,
            hash,
            "sha256",
            bytes,
            new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)))).Should().BeTrue();
    }

    private static LocalGame Game(string id, string name, params LocalLaunchProfile[] profiles) =>
        new(id, name, Profiles: profiles);

    private static LocalLaunchProfile Profile(
        string id,
        string? runnerId,
        string name,
        bool isDefault = true) =>
        new(
            id,
            name,
            Executable: "/bin/true",
            IsDefault: isDefault,
            RunnerId: runnerId);

    private static string VisibleText(IReadOnlyList<SurfaceSection> sections) =>
        string.Join(
            " ",
            sections.SelectMany(section => section.Items).SelectMany(item => new[]
            {
                item.Id,
                item.Title,
                item.Subtitle ?? string.Empty,
                item.Package?.Version ?? string.Empty,
                item.Package?.Provider ?? string.Empty,
                item.Package?.Channel ?? string.Empty,
                item.Package?.Architecture ?? string.Empty,
                item.Package?.Revision ?? string.Empty,
                item.Package?.Target ?? string.Empty,
                item.Package?.ReleaseTag ?? string.Empty,
                item.Package?.UpdateFrom ?? string.Empty,
            }));

    private sealed class StubRecipes : ILibraryRecipeAuthority
    {
        public IReadOnlyList<LocalGame> Games { get; set; } = [];

        public Task<IReadOnlyList<LocalGame>> ListAsync(CancellationToken ct = default) =>
            Task.FromResult(Games);

        public Task<LocalGame?> GetAsync(string id, CancellationToken ct = default) =>
            Task.FromResult(Games.FirstOrDefault(game =>
                game.Id.Equals(id, StringComparison.Ordinal)));

        public Task<LibraryAddResult> AddAsync(
            LocalGame game,
            CancellationToken ct = default) =>
            Task.FromResult(LibraryAddResult.Refused(
                LocalGameErrors.Invalid,
                "The test authority does not store recipes."));

        public Task<LocalGame?> UpdateMetadataAsync(
            string id,
            LibraryMetadataPatch patch,
            CancellationToken ct = default) =>
            Task.FromResult<LocalGame?>(null);

        public Task<LocalGame?> UpdateArtworkAsync(
            string id,
            LibraryArtworkPatch artwork,
            CancellationToken ct = default) =>
            Task.FromResult<LocalGame?>(null);

        public Task<LocalGame?> UpdateProfileOverridesAsync(
            string id,
            string profileId,
            Func<IReadOnlyDictionary<string, string>, IReadOnlyDictionary<string, string>> update,
            CancellationToken ct = default) =>
            Task.FromResult<LocalGame?>(null);
    }

    private sealed class ThrowingRecipes : ILibraryRecipeAuthority
    {
        public Task<IReadOnlyList<LocalGame>> ListAsync(CancellationToken ct = default) =>
            throw new InvalidOperationException("Recipe storage unavailable.");

        public Task<LocalGame?> GetAsync(string id, CancellationToken ct = default) =>
            throw new InvalidOperationException("Recipe storage unavailable.");

        public Task<LibraryAddResult> AddAsync(
            LocalGame game,
            CancellationToken ct = default) =>
            throw new InvalidOperationException("Recipe storage unavailable.");

        public Task<LocalGame?> UpdateMetadataAsync(
            string id,
            LibraryMetadataPatch patch,
            CancellationToken ct = default) =>
            throw new InvalidOperationException("Recipe storage unavailable.");

        public Task<LocalGame?> UpdateArtworkAsync(
            string id,
            LibraryArtworkPatch artwork,
            CancellationToken ct = default) =>
            throw new InvalidOperationException("Recipe storage unavailable.");

        public Task<LocalGame?> UpdateProfileOverridesAsync(
            string id,
            string profileId,
            Func<IReadOnlyDictionary<string, string>, IReadOnlyDictionary<string, string>> update,
            CancellationToken ct = default) =>
            throw new InvalidOperationException("Recipe storage unavailable.");
    }
}

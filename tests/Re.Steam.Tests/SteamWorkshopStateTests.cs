using FluentAssertions;

namespace Re.Steam.Tests;

public sealed class SteamWorkshopStateTests : IDisposable
{
    private const uint RimWorld = 294100;

    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "re-steam-workshop-tests", Guid.NewGuid().ToString("n"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
                TestDirectory.Delete(_root);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void ReadsEveryRecordedItemWithItsPublicationStamp()
    {
        var primary = Path.Combine(_root, "steam");
        Library(primary);
        WorkshopManifest(primary, """
            "AppWorkshop"
            {
                "appid" "294100"
                "WorkshopItemsInstalled"
                {
                    "2557224146"
                    {
                        "size" "1048576"
                        "timeupdated" "1700000000"
                        "manifest" "111"
                    }
                    "1234567890"
                    {
                        "size" "2048"
                        "timeupdated" "1700000100"
                        "manifest" "222"
                    }
                }
            }
            """);

        var state = Environment(primary).WorkshopState(RimWorld);

        state.AppId.Should().Be(RimWorld);
        state.Items.Should().HaveCount(2);
        state.Find(2557224146)!.TimeUpdated.Should().Be(1700000000);
        state.Find(2557224146)!.Size.Should().Be(1048576);
        state.Find(1234567890)!.ManifestId.Should().Be(222);
        state.Find(42).Should().BeNull();
    }

    [Fact]
    public void PrefersTheSubscribedDetailsBlockWhenBothExist()
    {
        var primary = Path.Combine(_root, "steam");
        Library(primary);
        WorkshopManifest(primary, """
            "AppWorkshop"
            {
                "WorkshopItemsInstalled"
                {
                    "2557224146" { "size" "1" "timeupdated" "100" "manifest" "1" }
                }
                "WorkshopItemDetails"
                {
                    "2557224146" { "size" "2" "timeupdated" "200" "manifest" "2" }
                }
            }
            """);

        var state = Environment(primary).WorkshopState(RimWorld);

        state.Find(2557224146)!.TimeUpdated.Should().Be(200);
        state.Find(2557224146)!.Size.Should().Be(2);
    }

    [Fact]
    public void FindsAnItemInAnyLibraryNotOnlyTheFirst()
    {
        var primary = Path.Combine(_root, "steam");
        var second = Path.Combine(_root, "library");
        Library(primary);
        Directory.CreateDirectory(Path.Combine(primary, "steamapps", "workshop", "content", "294100"));
        var secondItems = Path.Combine(
            second, "steamapps", "workshop", "content", "294100", "2557224146", "About");
        Directory.CreateDirectory(secondItems);
        File.WriteAllText(Path.Combine(secondItems, "About.xml"), "<ModMetaData />");
        var path = Path.Combine(primary, "steamapps", "libraryfolders.vdf");
        File.WriteAllText(path, $$"""
            "libraryfolders"
            {
                "0" { "path" "{{primary.Replace("\\", "\\\\")}}" }
                "1" { "path" "{{second.Replace("\\", "\\\\")}}" }
            }
            """);

        var environment = Environment(primary);

        environment.WorkshopItem(RimWorld, 2557224146).Should().Be(
            Path.Combine(second, "steamapps", "workshop", "content", "294100", "2557224146"));
        environment.WorkshopItem(RimWorld, 999).Should().BeNull();
    }

    [Fact]
    public void MeasuresRecordedWorkshopItemsAndNamesEachMismatch()
    {
        var primary = Path.Combine(_root, "steam");
        Library(primary);
        WorkshopManifest(primary, """
            "AppWorkshop"
            {
                "WorkshopItemsInstalled"
                {
                    "2557224146" { "size" "5" "timeupdated" "100" "manifest" "1" }
                    "1234567890" { "size" "10" "timeupdated" "200" "manifest" "2" }
                    "888" { "size" "1" "timeupdated" "250" "manifest" "4" }
                    "999" { "size" "1" "timeupdated" "300" "manifest" "3" }
                }
            }
            """);
        var content = Path.Combine(
            primary, "steamapps", "workshop", "content", "294100");
        WriteBytes(content, "2557224146", "a.txt", 2);
        WriteBytes(content, "2557224146", "nested/b.txt", 3);
        WriteBytes(content, "1234567890", "a.txt", 5);
        WriteBytes(content, "888", "a.txt", 2);

        var environment = Environment(primary);

        var items = environment.WorkshopIntegrity(RimWorld);

        items.Should().HaveCount(4);
        items.Single(item => item.ItemId == 2557224146).State
            .Should().Be(SteamWorkshopIntegrityState.Complete);
        items.Single(item => item.ItemId == 2557224146).ActualBytes.Should().Be(5);
        var incomplete = items.Single(item => item.ItemId == 1234567890);
        incomplete.State.Should().Be(SteamWorkshopIntegrityState.Incomplete);
        incomplete.ExpectedBytes.Should().Be(10);
        incomplete.ActualBytes.Should().Be(5);
        incomplete.NeedsRefresh.Should().BeTrue();
        items.Single(item => item.ItemId == 888).State
            .Should().Be(SteamWorkshopIntegrityState.Extra);
        items.Single(item => item.ItemId == 999).State
            .Should().Be(SteamWorkshopIntegrityState.Missing);
    }

    [Fact]
    public void UncheckedOrUnsizedWorkshopItemsAreUnknownInsteadOfCorrupt()
    {
        var primary = Path.Combine(_root, "steam");
        Library(primary);
        WorkshopManifest(primary, """
            "AppWorkshop"
            {
                "WorkshopItemsInstalled"
                {
                    "2557224146" { "size" "0" "timeupdated" "100" "manifest" "1" }
                }
            }
            """);
        Directory.CreateDirectory(Path.Combine(
            primary, "steamapps", "workshop", "content", "294100", "2557224146"));

        var environment = Environment(primary);

        environment.WorkshopIntegrity(RimWorld, 2557224146).State
            .Should().Be(SteamWorkshopIntegrityState.Unknown);
        environment.WorkshopIntegrity(RimWorld, 42).State
            .Should().Be(SteamWorkshopIntegrityState.Unknown);
        environment.WorkshopIntegrity(RimWorld, 42).ItemId.Should().Be(42);
    }

    [Fact]
    public void AnAppWithoutAManifestIsAnEmptyState()
    {
        var primary = Path.Combine(_root, "steam");
        Library(primary);

        Environment(primary).WorkshopState(RimWorld).Items.Should().BeEmpty();
    }

    [Fact]
    public void AMalformedManifestIsEmptyRatherThanFatal()
    {
        var primary = Path.Combine(_root, "steam");
        Library(primary);
        WorkshopManifest(primary, "\"AppWorkshop\" { \"WorkshopItemsInstalled\" { ");

        var state = Environment(primary).WorkshopState(RimWorld);

        state.Items.Should().BeEmpty();
    }

    private static SteamEnvironment Environment(string primary)
    {
        var environment = SteamEnvironment.Discover(
            [RimWorld], new SteamDiscoveryOptions(Root: primary, Home: primary));
        environment.Should().NotBeNull();
        return environment!;
    }

    private void Library(string primary)
    {
        Directory.CreateDirectory(Path.Combine(primary, "steamapps"));
        var path = Path.Combine(primary, "steamapps", "libraryfolders.vdf");
        File.WriteAllText(path, $$"""
            "libraryfolders"
            {
                "0" { "path" "{{primary.Replace("\\", "\\\\")}}" }
            }
            """);
        File.WriteAllText(
            Path.Combine(primary, "steamapps", "appmanifest_294100.acf"),
            """
            "AppState"
            {
                "appid" "294100"
                "name" "RimWorld"
                "installdir" "RimWorld"
                "StateFlags" "4"
            }
            """);
    }

    private static void WorkshopManifest(string primary, string content)
    {
        var directory = Path.Combine(primary, "steamapps", "workshop");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "appworkshop_294100.acf"), content);
    }

    private static void WriteBytes(
        string content,
        string item,
        string relative,
        int count)
    {
        var path = Path.Combine(content, item, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[count]);
    }
}

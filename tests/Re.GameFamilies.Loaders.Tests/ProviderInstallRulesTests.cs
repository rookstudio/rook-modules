using Re.GameKit;
using Re.Product;

namespace Re.GameFamilies.Loaders.Tests;

public sealed class ProviderInstallRulesTests
{
    private const string FomodConfig = """
        <config>
          <moduleName>Example</moduleName>
          <installSteps>
            <installStep name="Main">
              <optionalFileGroups>
                <group name="Variant" type="SelectExactlyOne">
                  <plugins>
                    <plugin name="A">
                      <files><file source="A/a.esp" destination="a.esp" /></files>
                    </plugin>
                    <plugin name="B">
                      <files><file source="B/b.esp" destination="b.esp" /></files>
                    </plugin>
                  </plugins>
                </group>
              </optionalFileGroups>
            </installStep>
          </installSteps>
        </config>
        """;

    [Fact]
    public void TheFomodRuleClaimsAConfigAndAsksForMissingAnswers()
    {
        var rule = ProviderInstallRules.FomodInstallRule(
            "example.fomod", "example.mod", priority: 10, gameVersion: "1.0");
        var archive = TestArchives.Zip(
            ("fomod/ModuleConfig.xml", FomodConfig),
            ("A/a.esp", "a"),
            ("B/b.esp", "b"));

        var plan = rule.TryPlan(
            archive,
            Request(),
            new List<string>());

        Assert.NotNull(plan);
        Assert.True(plan.NeedsChoice);
        Assert.Equal("example.fomod", plan.RuleId);
        Assert.False(string.IsNullOrEmpty(plan.PlanHash));
        var group = Assert.Single(plan.Choices);
        Assert.Equal("Variant", group.Id);
        Assert.False(group.Multiple);
        Assert.Equal(new[] { "A", "B" }, group.Options.Select(option => option.Id));
    }

    [Fact]
    public void TheFomodRuleMapsAnsweredSourcesAndPreservesThePlanHash()
    {
        var rule = ProviderInstallRules.FomodInstallRule(
            "example.fomod",
            "example.mod",
            priority: 10,
            gameVersion: "1.0",
            mapDestination: destination => $"BepInEx/plugins/Example/{destination}");
        var archive = TestArchives.Zip(
            ("fomod/ModuleConfig.xml", FomodConfig),
            ("A/a.esp", "a"),
            ("B/b.esp", "b"));
        var choices = new Dictionary<string, string> { ["Variant"] = "B" };

        var plan = rule.TryPlan(archive, Request(choices), new List<string>());

        Assert.NotNull(plan);
        Assert.False(plan.NeedsChoice);
        Assert.Equal("fomod", plan.Installer);
        var file = Assert.Single(plan.Files);
        Assert.Equal("BepInEx/plugins/Example/b.esp", file.Path);
        Assert.Equal("b", System.Text.Encoding.UTF8.GetString(file.Content));
        var expected = ContentFomodPlanner.Plan(
            archive,
            "1.0",
            new Re.Product.ContentInstallChoices(choices));
        Assert.Equal(expected.PlanHash, plan.PlanHash);
    }

    [Fact]
    public void TheFomodRuleResolvesFileDependenciesFromTheRequestInventory()
    {
        const string config = """
            <config>
              <moduleName>Conditional</moduleName>
              <installSteps>
                <installStep name="Main">
                  <optionalFileGroups>
                    <group name="All" type="SelectAll">
                      <plugins>
                        <plugin name="Base">
                          <files><file source="base.esp" destination="base.esp" /></files>
                        </plugin>
                      </plugins>
                    </group>
                  </optionalFileGroups>
                </installStep>
              </installSteps>
              <conditionalFileInstalls>
                <patterns>
                  <pattern>
                    <dependencies><fileDependency file="BepInEx/plugins/existing.esp" /></dependencies>
                    <files><file source="extra.esp" destination="extra.esp" /></files>
                  </pattern>
                </patterns>
              </conditionalFileInstalls>
            </config>
            """;
        var rule = ProviderInstallRules.FomodInstallRule(
            "example.fomod",
            "example.mod",
            priority: 10,
            gameVersion: "1.0",
            mapDestination: destination => $"BepInEx/plugins/{destination}");
        var archive = TestArchives.Zip(
            ("fomod/ModuleConfig.xml", config),
            ("base.esp", "base"),
            ("extra.esp", "extra"));

        var unresolved = rule.TryPlan(archive, Request(), new List<string>());

        Assert.NotNull(unresolved);
        Assert.Equal(new[] { "BepInEx/plugins/base.esp" }, unresolved.Files.Select(file => file.Path));
        Assert.Contains(unresolved.Warnings, warning =>
            warning.Contains("installed-file inventory", StringComparison.Ordinal));

        var inventory = new InstalledFileInventory(["BepInEx/plugins/existing.esp"]);
        var resolved = rule.TryPlan(
            archive,
            Request() with { Inventory = inventory },
            new List<string>());

        Assert.NotNull(resolved);
        Assert.Equal(
            new[] { "BepInEx/plugins/base.esp", "BepInEx/plugins/extra.esp" },
            resolved.Files.Select(file => file.Path));
        Assert.Empty(resolved.Warnings);
        var expected = ContentFomodPlanner.Plan(
            archive,
            "1.0",
            new ContentInstallChoices(),
            inventory);
        Assert.Equal(expected.PlanHash, resolved.PlanHash);
    }

    [Fact]
    public void TheFomodRuleRejectsASelectedSourceTheArchiveDoesNotCarry()
    {
        var rule = ProviderInstallRules.FomodInstallRule(
            "example.fomod", "example.mod", priority: 10, gameVersion: "1.0");
        var archive = TestArchives.Zip(
            ("fomod/ModuleConfig.xml", FomodConfig),
            ("B/b.esp", "b"));

        var exception = Assert.Throws<LoaderInstallPlanException>(() => rule.TryPlan(
            archive,
            Request(new Dictionary<string, string> { ["Variant"] = "A" }),
            new List<string>()));

        Assert.Equal(LoaderInstallPlanException.InvalidPlan, exception.Code);
    }

    [Fact]
    public void TheFomodRuleDoesNotClaimAnArchiveWithoutAConfig()
    {
        var rule = ProviderInstallRules.FomodInstallRule(
            "example.fomod", "example.mod", priority: 10);

        Assert.Null(rule.TryPlan(
            TestArchives.Zip(("mod.dll", "bytes")),
            Request(),
            new List<string>()));
    }

    [Fact]
    public void TheManualRuleMapsPrefixesAndSkipsRootDocumentation()
    {
        var rule = ProviderInstallRules.ManualInstallRule(
            "example.manual",
            "example.mod",
            [new ManualInstallMapping("Mod", "BepInEx/plugins/Mod")]);
        var archive = TestArchives.Zip(
            ("README.md", "pack docs"),
            ("Mod/plugin.dll", "bytes"),
            ("Other/ignored.dll", "ignored"));

        var plan = rule.TryPlan(archive, Request(), new List<string>());

        Assert.NotNull(plan);
        Assert.Equal("manual", plan.Installer);
        var file = Assert.Single(plan.Files);
        Assert.Equal("BepInEx/plugins/Mod/plugin.dll", file.Path);
        Assert.Equal("bytes", System.Text.Encoding.UTF8.GetString(file.Content));
    }

    [Fact]
    public void TheManualRuleSkipsRootDocumentationEvenForARootMapping()
    {
        var rule = ProviderInstallRules.ManualInstallRule(
            "example.manual",
            "example.mod",
            [new ManualInstallMapping(string.Empty, "BepInEx/plugins/Mod")]);
        var archive = TestArchives.Zip(
            ("README.md", "pack docs"),
            ("LICENSE", "legal"),
            ("plugin.dll", "bytes"));

        var plan = rule.TryPlan(archive, Request(), new List<string>());

        Assert.NotNull(plan);
        var file = Assert.Single(plan.Files);
        Assert.Equal("BepInEx/plugins/Mod/plugin.dll", file.Path);
    }

    [Fact]
    public void TheManualRuleRefusesAnUnsafeTarget()
    {
        var rule = ProviderInstallRules.ManualInstallRule(
            "example.manual",
            "example.mod",
            [new ManualInstallMapping("Mod", "../outside")]);

        var exception = Assert.Throws<LoaderInstallPlanException>(() => rule.TryPlan(
            TestArchives.Zip(("Mod/plugin.dll", "bytes")),
            Request(),
            new List<string>()));

        Assert.Equal(LoaderInstallPlanException.InvalidPlan, exception.Code);
    }

    [Fact]
    public void TheManualRuleReturnsNullWhenNoFileMatches()
    {
        var rule = ProviderInstallRules.ManualInstallRule(
            "example.manual",
            "example.mod",
            [new ManualInstallMapping("Mod", "BepInEx/plugins/Mod")]);

        Assert.Null(rule.TryPlan(
            TestArchives.Zip(("Other/plugin.dll", "bytes")),
            Request(),
            new List<string>()));
    }

    [Fact]
    public void APlanBuiltPositionallyKeepsTheEmptyHashAndInstallerDefaults()
    {
        var plan = new LoaderInstallPlan(
            "rule",
            "type",
            [new PackageFile("mod.dll", [1])],
            [],
            []);

        Assert.Equal(string.Empty, plan.PlanHash);
        Assert.Equal(string.Empty, plan.Installer);
    }

    private static LoaderInstallRequest Request(
        IReadOnlyDictionary<string, string>? choices = null) =>
        new(
            "Author",
            "Mod",
            "1.0.0",
            string.Empty,
            choices ?? new Dictionary<string, string>(StringComparer.Ordinal));
}

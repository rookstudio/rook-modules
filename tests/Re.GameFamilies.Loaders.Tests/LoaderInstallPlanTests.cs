using Re.Product;

namespace Re.GameFamilies.Loaders.Tests;

public sealed class LoaderInstallPlanTests
{
    [Fact]
    public void The_plan_install_api_passes_the_optional_file_inventory_to_rules()
    {
        IInstalledFileInventory? observed = null;
        var warnings = new List<string>();
        var family = Family(
            warnings,
            new LoaderInstallRule(
                "inventory",
                "inventory.mod",
                10,
                (_, request, _) =>
                {
                    observed = request.Inventory;
                    return Plan("inventory", "inventory.mod", "inventory/mod.dll");
                }));
        var archive = TestArchives.Zip(("payload.bin", "bytes"));
        var inventory = new InstalledFileInventory(["existing.esp"]);

        var withInventory = family.PlanInstall(
            archive,
            "Author",
            "Mod",
            "1.0.0",
            string.Empty,
            choices: null,
            warnings,
            inventory);
        Assert.Equal("inventory", withInventory.RuleId);
        Assert.Same(inventory, observed);

        observed = null;
        family.PlanInstall(
            archive,
            "Author",
            "Mod",
            "1.0.0",
            string.Empty,
            choices: null,
            warnings);
        Assert.Null(observed);
    }

    [Fact]
    public void The_highest_priority_rule_wins_and_records_its_mod_type()
    {
        var warnings = new List<string>();
        var family = Family(
            warnings,
            new LoaderInstallRule(
                "fallback",
                "fallback.mod",
                1,
                (_, _, _) => Plan("fallback", "fallback.mod", "fallback/mod.dll")),
            new LoaderInstallRule(
                "special",
                "special.mod",
                10,
                (zip, _, _) => Has(zip, "special/manifest.json")
                    ? Plan("special", "special.mod", "special/mod.dll")
                    : null));

        var plan = family.PlanInstall(
            TestArchives.Zip(("special/manifest.json", "{}")),
            "Author",
            "Mod",
            "1.0.0",
            string.Empty,
            choices: null,
            warnings);

        Assert.Equal("special", plan.RuleId);
        Assert.Equal("special.mod", plan.ModType);
        Assert.Equal("special/mod.dll", Assert.Single(plan.Files).Path);
        Assert.False(plan.NeedsChoice);
    }

    [Fact]
    public void A_rule_can_request_explicit_choices_and_then_resolve_them()
    {
        var warnings = new List<string>();
        var family = Family(
            warnings,
            new LoaderInstallRule(
                "choice",
                "choice.mod",
                10,
                (_, request, _) =>
                {
                    if (!request.Choices.TryGetValue("variant", out var variant))
                    {
                        return new LoaderInstallPlan(
                            "choice",
                            "choice.mod",
                            [],
                            [
                                new InstallChoiceGroup(
                                    "variant",
                                    "Variant",
                                    [
                                        new InstallChoiceOption("a", "A"),
                                        new InstallChoiceOption("b", "B"),
                                    ]),
                            ],
                            []);
                    }
                    return Plan("choice", "choice.mod", $"mods/{variant}.dll");
                }));

        var archive = TestArchives.Zip(("payload.bin", "bytes"));
        var first = family.PlanInstall(
            archive, "Author", "Mod", "1.0.0", string.Empty, choices: null, warnings);
        Assert.True(first.NeedsChoice);
        Assert.Equal("variant", Assert.Single(first.Choices).Id);

        var second = family.PlanInstall(
            archive,
            "Author",
            "Mod",
            "1.0.0",
            string.Empty,
            new Dictionary<string, string> { ["variant"] = "b" },
            warnings);
        Assert.False(second.NeedsChoice);
        Assert.Equal("mods/b.dll", Assert.Single(second.Files).Path);
    }

    [Fact]
    public void The_legacy_map_is_the_fallback_when_no_rule_matches()
    {
        var warnings = new List<string>();
        var family = Family(
            warnings,
            new LoaderInstallRule(
                "never",
                "never.mod",
                10,
                (_, _, _) => null));

        var plan = family.PlanInstall(
            TestArchives.Zip(("plugin.dll", "bytes")),
            "Author",
            "Mod",
            "1.0.0",
            string.Empty,
            choices: null,
            warnings);

        Assert.Equal("custom.loader", plan.RuleId);
        Assert.Equal("custom.loader", plan.ModType);
        Assert.Equal("fallback/Mod.dll", Assert.Single(plan.Files).Path);
    }

    [Fact]
    public void An_unsafe_or_duplicate_plan_is_refused()
    {
        var warnings = new List<string>();
        var family = Family(
            warnings,
            new LoaderInstallRule(
                "unsafe",
                "unsafe.mod",
                10,
                (_, _, _) => Plan(
                    "unsafe",
                    "unsafe.mod",
                    "../outside.dll",
                    "dup.dll",
                    "dup.dll")));

        var exception = Assert.Throws<LoaderInstallPlanException>(() => family.PlanInstall(
            TestArchives.Zip(("payload.bin", "bytes")),
            "Author",
            "Mod",
            "1.0.0",
            string.Empty,
            choices: null,
            warnings));

        Assert.Equal(LoaderInstallPlanException.InvalidPlan, exception.Code);
    }

    private static LoaderFamily Family(
        ICollection<string> warnings,
        params LoaderInstallRule[] rules) =>
        new(
            "custom.loader",
            "custom/v1",
            "custom.profile",
            null,
            "Custom",
            "custom/preloader.dll",
            ["custom"],
            ["custom/log.txt"],
            ["custom/config"],
            (zip, ns, name, variant, mapWarnings) =>
            {
                _ = zip;
                _ = ns;
                _ = variant;
                _ = mapWarnings;
                return [new PackageFile($"fallback/{name}.dll", [1])];
            })
        {
            InstallRules = rules,
        };

    private static LoaderInstallPlan Plan(string rule, string modType, params string[] paths) =>
        new(
            rule,
            modType,
            paths.Select(path => new PackageFile(path, [1])).ToArray(),
            [],
            []);

    private static bool Has(byte[] zip, string path) =>
        ArchiveReader.Read(zip).Any(entry => string.Equals(
            entry.Path, path, StringComparison.Ordinal));
}

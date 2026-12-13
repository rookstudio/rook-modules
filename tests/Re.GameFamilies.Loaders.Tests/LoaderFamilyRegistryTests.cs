namespace Re.GameFamilies.Loaders.Tests;

public sealed class LoaderFamilyRegistryTests
{
    [Fact]
    public void Default_registry_contains_the_built_in_families_in_order()
    {
        var registry = new LoaderFamilyRegistry();

        Assert.Equal(
            new[] { "bepinex5.loader", "bepinex6.loader", "melonloader.loader" },
            registry.All.Select(family => family.Primitive).ToArray());
        Assert.Same(registry.All[2], registry.Require("melonloader.loader"));
    }

    [Fact]
    public void A_family_can_be_added_and_removed_without_touching_the_built_ins()
    {
        var registry = new LoaderFamilyRegistry();
        var custom = Family("northstar.loader", "northstar");

        Assert.True(registry.Register(custom));
        Assert.Same(custom, registry.Find("northstar.loader"));
        Assert.Equal(4, registry.All.Count);
        Assert.False(registry.Register(custom));
        Assert.True(registry.Remove("northstar.loader"));
        Assert.Null(registry.Find("northstar.loader"));
        Assert.False(registry.Remove("northstar.loader"));
        Assert.Equal(3, registry.All.Count);
    }

    [Fact]
    public void An_explicit_seed_does_not_implicitly_add_the_built_ins()
    {
        var custom = Family("northstar.loader", "northstar");

        var registry = new LoaderFamilyRegistry([custom]);

        Assert.Single(registry.All);
        Assert.Same(custom, registry.Find("northstar.loader"));
        Assert.Null(registry.Find("melonloader.loader"));
    }

    private static LoaderFamily Family(string primitive, string family) =>
        new(
            primitive,
            family,
            "content-profile",
            null,
            family,
            "loader.dll",
            ["loader"],
            ["loader.log"],
            ["config"],
            (_, _, _, _, _) => []);
}

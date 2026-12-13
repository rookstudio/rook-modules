namespace Re.GameFamilies.Loaders.Tests;

public sealed class LoaderFamilyRegistryTests
{
    [Fact]
    public void An_empty_registry_does_not_invent_a_family()
    {
        var registry = new LoaderFamilyRegistry();

        Assert.Empty(registry.All);
        Assert.Null(registry.Find("bepinex5.loader"));
    }

    [Fact]
    public void Families_are_built_from_providers_in_declaration_order()
    {
        var registry = LoaderFamilyRegistry.FromProviders(
            "test",
            new Provider([Family("bepinex5.loader", "bepinex")]),
            new Provider([Family("melonloader.loader", "melonloader")]));

        Assert.Equal(
            new[] { "bepinex5.loader", "melonloader.loader" },
            registry.All.Select(family => family.Primitive).ToArray());
        Assert.Same(registry.All[1], registry.Require("melonloader.loader"));
        Assert.All(registry.Entries, entry => Assert.Equal("test", entry.Owner));
    }

    [Fact]
    public void A_family_can_be_added_and_removed_without_touching_other_providers()
    {
        var registry = LoaderFamilyRegistry.FromProviders(
            "test",
            new Provider([Family("bepinex5.loader", "bepinex")]));
        var custom = Family("northstar.loader", "northstar");

        Assert.True(registry.Register(custom, "extra"));
        Assert.Same(custom, registry.Find("northstar.loader"));
        Assert.Equal(2, registry.All.Count);
        Assert.False(registry.Register(custom));
        Assert.True(registry.Remove("northstar.loader"));
        Assert.Null(registry.Find("northstar.loader"));
        Assert.False(registry.Remove("northstar.loader"));
        Assert.Single(registry.All);
        Assert.Single(registry.Conflicts);
    }

    [Fact]
    public void An_explicit_seed_stays_explicit()
    {
        var custom = Family("northstar.loader", "northstar");

        var registry = new LoaderFamilyRegistry([custom], "test");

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

    private sealed class Provider(IReadOnlyList<LoaderFamily> families) : ILoaderFamilyProvider
    {
        public IReadOnlyList<LoaderFamily> Families { get; } = families;
    }
}

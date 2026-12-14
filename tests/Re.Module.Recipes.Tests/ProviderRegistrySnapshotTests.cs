using FluentAssertions;
using Re.GameFamilies.Content;

namespace Re.Module.Recipes.Tests;

public sealed class ProviderRegistrySnapshotTests
{
    private static readonly PackageSourceDescriptor Descriptor = new(
        "test-source",
        "test-source.primitive",
        "test-source-ecosystem",
        "Test source",
        "Test source",
        "https://example.invalid",
        "test-catalog",
        []);

    [Fact]
    public void Descriptor_snapshot_is_cached_and_invalidated_on_register_and_remove()
    {
        var registry = new PackageSourceRegistry();
        var firstProvider = new CountingProvider(Descriptor);
        registry.Register(firstProvider, "test");

        var firstDescriptors = registry.Descriptors;
        Assert.Same(firstDescriptors, registry.Descriptors);
        Assert.Single(firstDescriptors);
        Assert.Equal(0, firstProvider.CatalogReads);

        var firstEntries = registry.Entries;
        Assert.Same(firstEntries, registry.Entries);

        var secondDescriptor = Descriptor with
        {
            Kind = "second-source",
            Primitive = "second-source.primitive",
        };
        registry.Register(new CountingProvider(secondDescriptor), "test");

        var secondDescriptors = registry.Descriptors;
        Assert.NotSame(firstDescriptors, secondDescriptors);
        secondDescriptors.Select(d => d.Kind).Should().Equal("test-source", "second-source");
        Assert.NotSame(firstEntries, registry.Entries);

        Assert.True(registry.Remove("second-source"));
        var thirdDescriptors = registry.Descriptors;
        Assert.NotSame(secondDescriptors, thirdDescriptors);
        thirdDescriptors.Select(d => d.Kind).Should().Equal("test-source");
    }

    [Fact]
    public void Catalog_snapshot_is_loaded_lazily_and_recomputed_after_invalidation()
    {
        var registry = new PackageSourceRegistry();
        var firstProvider = new CountingProvider(Descriptor);
        registry.Register(firstProvider, "test");

        registry.Descriptors.Should().ContainSingle();
        firstProvider.CatalogReads.Should().Be(0);

        var firstCatalogs = registry.Catalogs;
        Assert.Same(firstCatalogs, registry.Catalogs);
        Assert.Single(firstCatalogs);
        Assert.Equal(1, firstProvider.CatalogReads);

        var secondDescriptor = Descriptor with
        {
            Kind = "second-source",
            Primitive = "second-source.primitive",
        };
        var secondProvider = new CountingProvider(secondDescriptor);
        registry.Register(secondProvider, "test");

        var secondCatalogs = registry.Catalogs;
        Assert.NotSame(firstCatalogs, secondCatalogs);
        Assert.Equal(2, secondCatalogs.Count);
        Assert.Equal(2, firstProvider.CatalogReads);
        Assert.Equal(1, secondProvider.CatalogReads);

        Assert.True(registry.Remove("second-source"));
        var thirdCatalogs = registry.Catalogs;
        Assert.NotSame(secondCatalogs, thirdCatalogs);
        Assert.Single(thirdCatalogs);
        Assert.Equal(3, firstProvider.CatalogReads);
    }

    [Fact]
    public void Rejection_snapshot_is_cached_and_invalidated_by_a_new_rejection()
    {
        var registry = new PackageSourceRegistry();
        registry.Register(new CountingProvider(Descriptor, contractVersion: 99), "test");

        var first = registry.Rejections;
        Assert.Same(first, registry.Rejections);
        Assert.Single(first);

        registry.Register(
            new CountingProvider(Descriptor with { Kind = "other" }, contractVersion: 99),
            "second");
        var second = registry.Rejections;
        Assert.NotSame(first, second);
        Assert.Equal(2, second.Count);
    }

    private sealed class CountingProvider(
        PackageSourceDescriptor descriptor,
        int contractVersion = PackageSourceRegistry.SupportedContractVersion)
        : IPackageSourceProvider
    {
        private int _catalogReads;

        public PackageSourceDescriptor Descriptor { get; } = descriptor;

        public int ContractVersion { get; } = contractVersion;

        public int CatalogReads => Volatile.Read(ref _catalogReads);

        public PackageGameCatalog Catalog
        {
            get
            {
                Interlocked.Increment(ref _catalogReads);
                return PackageGameCatalog.Empty();
            }
        }

        public IPackageSource? Open(string community)
        {
            _ = community;
            return null;
        }
    }
}

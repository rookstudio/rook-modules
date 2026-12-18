using Re.Abi;
using Re.Module.Sdk;
using Re.Product;
using Re.Vocab.Core;

namespace Re.Module.Library.Metadata;

/// <summary>Exports the metadata operations, registers the metadata commands and owns the ordered
/// metadata-provider point. The built-in providers are ordinary contributions so a package can
/// join the same chain without a production hook.</summary>
internal sealed class MetadataLibraryPlugin(
    MetadataOperations operations,
    ExtensionPointSlot<ILibraryMetadataProvider> providerSlot) : IPlugin
{
    internal static readonly PluginId Id = new("re.product.library.metadata");

    private static readonly ExtensionPointPolicy ProviderPolicy = new(
        Cardinality.Many,
        Ordering.Priority,
        OnConflict.AllHonored,
        MinimumTrust: TrustLevel.Unsigned,
        Wire: WireMode.InProcessOnly);

    public void Configure(IPluginBuilder builder)
    {
        PayloadMetadata.Register(MetadataLibraryJsonContext.Default);
        builder.DefineExtensionPoint<ILibraryMetadataProvider>(
            LibraryExtensionPoints.Metadata, ProviderPolicy);
        foreach (var (provider, priority) in LibraryMetadataBuiltIns.Contributions())
        {
            builder.Contribute<ILibraryMetadataProvider>(
                LibraryExtensionPoints.Metadata,
                provider,
                new ContributionMeta(priority));
        }

        builder.Export<IMetadataOperations>(_ => operations);
        builder.AddMetadataLibraryCommands();
    }

    public Task ActivateAsync(IActivationContext context, CancellationToken ct)
    {
        providerSlot.Bind(context.TryExtensionPoint<ILibraryMetadataProvider>(
            LibraryExtensionPoints.Metadata, out var point)
            ? point
            : null);
        return Task.CompletedTask;
    }

    public Task DeactivateAsync(CancellationToken ct)
    {
        providerSlot.Unbind();
        return Task.CompletedTask;
    }
}

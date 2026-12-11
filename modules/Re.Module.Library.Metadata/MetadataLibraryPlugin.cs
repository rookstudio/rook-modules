using Re.Abi;
using Re.Product;
using Re.Vocab.Core;

namespace Re.Module.Library.Metadata;

/// <summary>Exports the metadata operations and registers the metadata commands.</summary>
internal sealed class MetadataLibraryPlugin(MetadataOperations operations) : IPlugin
{
    internal static readonly PluginId Id = new("re.product.library.metadata");

    public void Configure(IPluginBuilder builder)
    {
        builder.Export<IMetadataOperations>(_ => operations);
        builder.AddMetadataLibraryCommands();
    }

    public Task ActivateAsync(IActivationContext context, CancellationToken ct) =>
        Task.CompletedTask;

    public Task DeactivateAsync(CancellationToken ct) => Task.CompletedTask;
}

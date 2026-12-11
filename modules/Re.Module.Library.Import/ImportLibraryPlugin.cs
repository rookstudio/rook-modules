using Re.Abi;
using Re.Product;
using Re.Vocab.Core;

namespace Re.Module.Library.Import;

/// <summary>Exports the import operations and registers the import command.</summary>
internal sealed class ImportLibraryPlugin(ImportOperations operations) : IPlugin
{
    internal static readonly PluginId Id = new("re.product.library.import");

    public void Configure(IPluginBuilder builder)
    {
        builder.Export<IImportOperations>(_ => operations);
        builder.AddImportLibraryCommands();
    }

    public Task ActivateAsync(IActivationContext context, CancellationToken ct) =>
        Task.CompletedTask;

    public Task DeactivateAsync(CancellationToken ct) => Task.CompletedTask;
}

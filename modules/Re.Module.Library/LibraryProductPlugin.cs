using Re.Abi;
using Re.Module.Sdk;
using Re.Product;

namespace Re.Module.Library;

/// <summary>Registers the unified catalog and its <c>rl library</c> browse/organize/play
/// surface. Local recipes and game modules contribute themselves through the platform registry;
/// this plugin owns no recipe and no process.</summary>
internal sealed class LibraryProductPlugin(LibraryOperations operations) : IPlugin
{
    internal static readonly PluginId Id = new("re.product.library");

    public void Configure(IPluginBuilder builder)
    {
        PayloadMetadata.Register(LibraryJsonContext.Default);
        builder.Export<ILibraryOperations>(_ => operations);
        builder.AddLibraryCommands();
    }

    public Task ActivateAsync(IActivationContext context, CancellationToken ct) =>
        Task.CompletedTask;

    public Task DeactivateAsync(CancellationToken ct) => Task.CompletedTask;
}

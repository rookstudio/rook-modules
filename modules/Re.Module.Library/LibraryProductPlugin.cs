using Re.Abi;
using Re.Module.Sdk;

namespace Re.Module.Library;

/// <summary>Registers the local library and its <c>rl library</c> surface. A local entry is a
/// launch recipe, not an installed ecosystem: Steam, GOG, Wine and emulators stay external.</summary>
internal sealed class LibraryProductPlugin(LibraryOperations operations) : IPlugin
{
    internal static readonly PluginId Id = new("re.product.library");

    public void Configure(IPluginBuilder builder)
    {
        builder.Export<ILibraryOperations>(_ => operations);
        builder.AddLibraryCommands();
    }

    public Task ActivateAsync(IActivationContext context, CancellationToken ct) =>
        Task.CompletedTask;

    public Task DeactivateAsync(CancellationToken ct) => Task.CompletedTask;
}

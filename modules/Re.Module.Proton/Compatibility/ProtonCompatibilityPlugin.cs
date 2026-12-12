using Re.Abi;
using Re.Product;
using Re.Vocab.Core;

namespace Re.Module.Proton.Compatibility;

/// <summary>Exports the compatibility surface and the narrow runtime seam the local recipe module
/// imports when it is present.</summary>
internal sealed class ProtonCompatibilityPlugin(CompatibilityOperations operations) : IPlugin
{
    internal static readonly PluginId Id = new("re.product.proton.compat");

    public void Configure(IPluginBuilder builder)
    {
        builder.Export<ICompatibilityOperations>(_ => operations);
        builder.Export<ICompatibilityRuntime>(_ => operations);
        builder.AddCompatibilityLibraryCommands();
    }

    public Task ActivateAsync(IActivationContext context, CancellationToken ct) =>
        Task.CompletedTask;

    public Task DeactivateAsync(CancellationToken ct) => Task.CompletedTask;
}

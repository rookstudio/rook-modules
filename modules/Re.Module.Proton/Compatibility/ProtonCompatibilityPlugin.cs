using Re.Abi;
using Re.Product;
using Re.Vocab.Core;

namespace Re.Module.Proton.Compatibility;

/// <summary>Exports the compatibility command surface and contributes the managed-runner runtime
/// to the compatibility point owned by the local recipe module.</summary>
internal sealed class ProtonCompatibilityPlugin(CompatibilityOperations operations) : IPlugin
{
    internal static readonly PluginId Id = new("re.product.proton.compat");

    public void Configure(IPluginBuilder builder)
    {
        PayloadMetadata.Register(ProtonJsonContext.Default);
        builder.Export<ICompatibilityOperations>(_ => operations);
        builder.Contribute<ICompatibilityRuntime>(
            LibraryExtensionPoints.Compatibility,
            operations,
            new ContributionMeta(Description: "Managed Wine/Proton runners"));
        builder.AddCompatibilityLibraryCommands();
    }

    public Task ActivateAsync(IActivationContext context, CancellationToken ct) =>
        Task.CompletedTask;

    public Task DeactivateAsync(CancellationToken ct) => Task.CompletedTask;
}

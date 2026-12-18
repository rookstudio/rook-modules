using Re.Abi;
using Re.Product;
using Re.Vocab.Core;

namespace Re.Module.Library.Install;

/// <summary>Exports the installer operations and registers the installer commands.</summary>
internal sealed class InstallLibraryPlugin(InstallOperations operations) : IPlugin
{
    internal static readonly PluginId Id = new("re.product.library.install");

    public void Configure(IPluginBuilder builder)
    {
        PayloadMetadata.Register(InstallLibraryJsonContext.Default);
        builder.Export<IInstallOperations>(_ => operations);
        builder.AddInstallLibraryCommands();
    }

    public Task ActivateAsync(IActivationContext context, CancellationToken ct) =>
        Task.CompletedTask;

    public Task DeactivateAsync(CancellationToken ct) => Task.CompletedTask;
}

using Re.Abi;
using Re.Module.Sdk;
using Re.Product;

namespace Re.Module.Library.Import;

/// <summary>Exports the import operations, declares the launcher-import point, contributes the
/// built-in scanners and registers the import command.</summary>
internal sealed class ImportLibraryPlugin(
    ImportOperations operations,
    ExtensionPointSlot<ILibraryImportSource> sources) : IPlugin
{
    internal static readonly PluginId Id = new("re.product.library.import");

    public void Configure(IPluginBuilder builder)
    {
        builder.DefineExtensionPoint<ILibraryImportSource>(
            LibraryExtensionPoints.Import,
            new ExtensionPointPolicy(
                Cardinality.Many,
                Ordering.Priority,
                OnConflict.AllHonored,
                MinimumTrust: TrustLevel.Unsigned,
                Wire: WireMode.InProcessOnly));

        for (var index = 0; index < LibraryImportSources.BuiltIn.Count; index++)
        {
            builder.Contribute(
                LibraryExtensionPoints.Import,
                (ILibraryImportSource)LibraryImportSources.BuiltIn[index],
                new ContributionMeta(
                    Priority: (LibraryImportSources.BuiltIn.Count - index) * 100,
                    Description: "Built-in launcher import source."));
        }

        builder.Export<IImportOperations>(_ => operations);
        builder.AddImportLibraryCommands();
    }

    public Task ActivateAsync(IActivationContext context, CancellationToken ct)
    {
        if (context.TryExtensionPoint<ILibraryImportSource>(
            LibraryExtensionPoints.Import, out var point))
        {
            sources.Bind(point);
        }
        else
        {
            sources.Unbind();
        }

        return Task.CompletedTask;
    }

    public Task DeactivateAsync(CancellationToken ct)
    {
        sources.Unbind();
        return Task.CompletedTask;
    }
}

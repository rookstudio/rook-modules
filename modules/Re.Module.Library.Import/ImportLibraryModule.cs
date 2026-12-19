using Re.Abi;
using Re.Module.Sdk;
using Re.Product;

[assembly: LauncherModuleContract(ModuleContract.Version)]

namespace Re.Module.Library.Import;

/// <summary>The optional read-only import provider for the library. It scans another launcher's
/// files and proposes local recipes through the <c>library.local</c> authority; it never runs the
/// source client and never writes the recipe store directly.</summary>
public sealed class ImportLibraryModule : ILauncherModule
{
    /// <inheritdoc />
    public string Id => "library.import";

    /// <inheritdoc />
    public IReadOnlyList<ModuleCommandGroup> Groups =>
    [
        new("library", "Import local recipes from other launchers", 35),
    ];

    /// <inheritdoc />
    public void Configure(IModuleConfiguration builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var authority = builder.Services.Require<ILibraryRecipeAuthority>();
        var options = builder.Services.Require<ModuleOptions>();
        var sources = new ExtensionPointSlot<ILibraryImportSource>();
        var operations = new ImportOperations(authority, options, sources);
        builder.AddPlugin(
            ImportLibraryPlugin.Id, new ImportLibraryPlugin(operations, sources));
    }
}

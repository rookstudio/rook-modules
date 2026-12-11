using Re.Abi;
using Re.Module.Sdk;
using Re.Product;

[assembly: LauncherModuleContract(ModuleContract.Version)]

namespace Re.Module.Library.Import;

/// <summary>The optional read-only import provider for the library. It scans another launcher's
/// files and writes local recipes through the shared recipe store; it never runs the source
/// client and never references the recipe launch module.</summary>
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
    public void Register(IModuleBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var store = builder.Services.Require<IStore>();
        var options = builder.Services.Require<ModuleOptions>();
        var operations = new ImportOperations(new LibraryRecipeStore(store), options);
        builder.AddPlugin(ImportLibraryPlugin.Id, new ImportLibraryPlugin(operations));
    }
}

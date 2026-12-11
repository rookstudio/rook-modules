using Re.Abi;
using Re.Module.Sdk;
using Re.Product;

[assembly: LauncherModuleContract(ModuleContract.Version)]

namespace Re.Module.Library.Metadata;

/// <summary>The optional artwork and online-metadata provider for the library. Network access and
/// provider credentials stay here; the core and local modules never need them.</summary>
public sealed class MetadataLibraryModule : ILauncherModule
{
    /// <inheritdoc />
    public string Id => "library.metadata";

    /// <inheritdoc />
    public IReadOnlyList<ModuleCommandGroup> Groups =>
    [
        new("library", "Cache artwork and fetch online metadata", 35),
    ];

    /// <inheritdoc />
    public void Register(IModuleBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var store = builder.Services.Require<IStore>();
        var options = builder.Services.Require<ModuleOptions>();
        var operations = new MetadataOperations(
            new LibraryRecipeStore(store),
            options,
            new LibraryArtworkCache(options),
            builder.Services.Find<HttpClient>());
        builder.AddPlugin(
            MetadataLibraryPlugin.Id,
            new MetadataLibraryPlugin(operations));
    }
}

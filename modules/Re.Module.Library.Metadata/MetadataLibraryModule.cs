using Re.Abi;
using Re.Module.Sdk;
using Re.Product;

[assembly: LauncherModuleContract(ModuleContract.Version)]

namespace Re.Module.Library.Metadata;

/// <summary>The optional artwork and online-metadata provider for the library. Network access and
/// provider credentials stay here; it patches recipes only through the <c>library.local</c>
/// authority, which keeps manual fields ahead of online values.</summary>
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
    public void Configure(IModuleConfiguration builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var authority = builder.Services.Require<ILibraryRecipeAuthority>();
        var options = builder.Services.Require<ModuleOptions>();
        var providerSlot = new ExtensionPointSlot<ILibraryMetadataProvider>();
        var operations = new MetadataOperations(
            authority,
            options,
            new LibraryArtworkCache(options),
            builder.Services.Find<HttpClient>(),
            providerSlot);
        builder.AddPlugin(
            MetadataLibraryPlugin.Id,
            new MetadataLibraryPlugin(operations, providerSlot));
    }
}

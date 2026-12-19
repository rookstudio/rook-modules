using Re.Abi;
using Re.Module.Sdk;
using Re.Product;

[assembly: LauncherModuleContract(ModuleContract.Version)]

namespace Re.Module.Library.Install;

/// <summary>The optional typed installer provider for local library recipes. It owns downloads,
/// extraction and typed execution steps, then adds the installed entry through the
/// <c>library.local</c> recipe authority; it does not launch the installed game.</summary>
public sealed class InstallLibraryModule : ILauncherModule
{
    /// <inheritdoc />
    public string Id => "library.install";

    /// <inheritdoc />
    public IReadOnlyList<ModuleCommandGroup> Groups =>
    [
        new("library", "Install local library recipes", 35),
    ];

    /// <inheritdoc />
    public void Configure(IModuleConfiguration builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var store = builder.Services.Require<IStore>();
        var authority = builder.Services.Require<ILibraryRecipeAuthority>();
        var options = builder.Services.Require<ModuleOptions>();
        var operations = new InstallOperations(
            authority,
            new LibraryInstallRepository(store),
            options);
        builder.AddPlugin(InstallLibraryPlugin.Id, new InstallLibraryPlugin(operations));
    }
}

using Re.Abi;
using Re.Module.Sdk;

[assembly: LauncherModuleContract(ModuleContract.Version)]

namespace Re.Module.Library;

/// <summary>A local, store-neutral game library: catalogue metadata and named launch profiles for
/// native games, Wine prefixes, emulator frontends and wrapper commands. It is an extension
/// module, not a game ecosystem, so a game entry names its own runner and the base launcher stays
/// game-free.</summary>
public sealed class LibraryModule : ILauncherModule
{
    /// <inheritdoc />
    public string Id => "library";

    /// <inheritdoc />
    public IReadOnlyList<ModuleCommandGroup> Groups =>
    [
        new("library", "Manage, import and launch local games", 35),
    ];

    /// <inheritdoc />
    public void Register(IModuleBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var store = builder.Services.Require<IStore>();
        var repository = new LibraryRepository(store);
        var managedRunners = new ManagedRunnerRepository(store);
        var managedComponents = new ManagedComponentRepository(store);
        var options = builder.Services.Find<ModuleOptions>()
            ?? new ModuleOptions(
                false, null, new Dictionary<string, string>(StringComparer.Ordinal));

        // Cards are read once at module load, like every other launcher contribution. A new or
        // removed recipe is visible to one-shot commands immediately and to a running daemon after
        // its module set reloads.
        foreach (var game in repository.ListAsync().GetAwaiter().GetResult())
            builder.AddLauncherGame(new LibraryLauncherGame(repository, game.Id, game.Name));

        builder.AddPlugin(
            LibraryProductPlugin.Id,
            new LibraryProductPlugin(new LibraryOperations(
                repository, managedRunners, managedComponents, options)));
        builder.AddDoctorProbe(new LibraryDoctorProbe(repository, options));
    }
}

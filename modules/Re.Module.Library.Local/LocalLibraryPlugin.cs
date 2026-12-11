using Re.Abi;
using Re.Module.Sdk;
using Re.Vocab.Core;

namespace Re.Module.Library.Local;

/// <summary>Registers the local-recipe surface, its platform card provider and the launchable
/// subject the core library routes through <c>LaunchWorkflow</c>.</summary>
internal sealed class LocalLibraryPlugin(
    LibraryOperations operations,
    LocalRecipeLaunch launch,
    LocalRecipeStorage storage) : IPlugin
{
    internal static readonly PluginId Id = new("re.product.library.local");

    public void Configure(IPluginBuilder builder)
    {
        builder.Contribute(
            VocabularyPoints.SubjectKinds,
            new SubjectKindDeclaration(
                LocalRecipeLaunch.Kind,
                [Aspects.Launchable],
                "Local game recipe"));
        builder.Export<ILaunchable>(_ => launch);
        builder.Export<IStorageBoundaryProvider>(_ => storage);
        builder.Export<ILocalLibraryOperations>(_ => operations);
        builder.AddLocalLibraryCommands();
    }

    public Task ActivateAsync(IActivationContext context, CancellationToken ct) =>
        Task.CompletedTask;

    public Task DeactivateAsync(CancellationToken ct) => Task.CompletedTask;
}

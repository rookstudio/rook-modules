using Re.Abi;
using Re.Module.Sdk;
using Re.Product;
using Re.Vocab.Core;

namespace Re.Module.Library.Local;

/// <summary>Registers the local-recipe surface, its platform card provider and the launchable
/// subject the core library routes through <c>ILaunchWorkflow</c>.</summary>
internal sealed class LocalLibraryPlugin(
    LibraryRecipeStore repository,
    LibraryOverlayRepository overlay,
    IPlayStats? playStats,
    ExtensionPointSlot<ICompatibilityRuntime> compatibility) : IPlugin
{
    internal static readonly PluginId Id = new("re.product.library.local");

    private readonly ExtensionPointSlot<ICompatibilityRuntime> _compatibility = compatibility;

    public void Configure(IPluginBuilder builder)
    {
        PayloadMetadata.Register(LocalLibraryJsonContext.Default);
        builder.DefineExtensionPoint<ICompatibilityRuntime>(
            LibraryExtensionPoints.Compatibility,
            new ExtensionPointPolicy(
                Cardinality.One,
                Ordering.Priority,
                OnConflict.Fail,
                MinimumTrust: TrustLevel.Signed,
                Wire: WireMode.InProcessOnly));
        var operations = new LibraryOperations(repository, overlay, _compatibility, playStats);
        var launch = new LocalRecipeLaunch(repository);
        var storage = new LocalRecipeStorage(repository);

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

    public Task ActivateAsync(IActivationContext context, CancellationToken ct)
    {
        _compatibility.Bind(context.TryExtensionPoint<ICompatibilityRuntime>(
            LibraryExtensionPoints.Compatibility, out var point)
            ? point
            : null);
        return Task.CompletedTask;
    }

    public Task DeactivateAsync(CancellationToken ct)
    {
        _compatibility.Unbind();
        return Task.CompletedTask;
    }
}

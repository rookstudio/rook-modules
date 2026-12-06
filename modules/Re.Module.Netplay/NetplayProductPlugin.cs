using Re.Abi;
using Re.Module.Sdk;

namespace Re.Module.Netplay;

/// <summary>Registers the netplay use cases and the `rl party` command declarations.</summary>
internal sealed class NetplayProductPlugin(IPartyOperations operations) : IPlugin
{
    internal static readonly PluginId Id = new("re.product.netplay");

    /// <inheritdoc />
    public void Configure(IPluginBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Export<IPartyOperations>(_ => operations);
        builder.AddPartyCommands();
    }

    /// <inheritdoc />
    public Task ActivateAsync(IActivationContext context, CancellationToken ct) => Task.CompletedTask;

    /// <inheritdoc />
    public Task DeactivateAsync(CancellationToken ct) => Task.CompletedTask;
}

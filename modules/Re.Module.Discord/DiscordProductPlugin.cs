using Re.Abi;
using Re.Module.Sdk;
using Re.Product;

namespace Re.Module.Discord;

/// <summary>Registers the Discord locals and starts the daemon observation loop. A one-shot CLI
/// still gets the commands, but only the long-lived daemon publishes activity.</summary>
internal sealed class DiscordProductPlugin(DiscordPresenceService service) : IPlugin
{
    internal static readonly PluginId Id = new("re.product.discord");

    /// <inheritdoc />
    public void Configure(IPluginBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        PayloadMetadata.Register(DiscordJsonContext.Default);
        builder.Component<DiscordSettingsRecord>();
        builder.Component<DiscordStateRecord>();
        builder.Component<DiscordGameModesRecord>();
        builder.Component<DiscordPendingJoinRecord>();
        builder.Export<IDiscordOperations>(_ => service);
        builder.AddDiscordCommands();
    }

    /// <inheritdoc />
    public Task ActivateAsync(IActivationContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        return service.StartAsync(context.Log, context.Lifetime);
    }

    /// <inheritdoc />
    public Task DeactivateAsync(CancellationToken ct) => service.StopAsync();
}

using Re.Abi;
using Re.Contracts.Commands;
using Re.Product;

namespace Re.Module.Proton;

/// <summary>The Proton manager's product use cases. Every operation is local except an explicit
/// catalog archive download; no operation starts Steam.</summary>
public interface IProtonOperations : IProductOperations;

/// <summary>Lists Proton builds visible to Steam and this module.</summary>
[Payload(typeof(ProtonToolsView))]
[Command("re.product/proton.list", Summary = "List Proton compatibility tools",
    Execution = CommandExecution.ReadOnly,
    Description =
        "Reads Steam's Proton builds, Steam compatibilitytools.d, system compatibilitytools.d and "
        + "the tools this module installed. It never starts Steam or Proton.",
    Examples = new[] { "rl proton list", "rl proton list --json" })]
public sealed class ProtonListCommand(IProtonOperations service)
    : ProductCommand<IProtonOperations, ProtonListInput>(service, "proton.list");

/// <summary>Input for the Proton inventory.</summary>
public sealed record ProtonListInput();

/// <summary>Lists the pinned Proton catalog.</summary>
[Payload(typeof(ProtonCatalogView))]
[Command("re.product/proton.catalog", Summary = "List the Proton catalog",
    Execution = CommandExecution.ReadOnly,
    Description =
        "Shows the pinned Proton builds this module knows how to verify and install. Filter by "
        + "provider or by stable/preview channel; use --url with --sha512 for another build.",
    Examples = new[]
    {
        "rl proton catalog",
        "rl proton catalog --provider proton-cachyos --channel preview",
    })]
public sealed class ProtonCatalogCommand(IProtonOperations service)
    : ProductCommand<IProtonOperations, ProtonCatalogInput>(service, "proton.catalog");

/// <summary>Input for the pinned catalog.</summary>
public sealed record ProtonCatalogInput(
    [property: Option("--provider", help: "Filter by provider id, e.g. proton-ge.")]
    string? Provider = null,
    [property: Option("--channel", help: "Filter by stable, preview or legacy.")]
    string? Channel = null);

/// <summary>Installs or replaces one Proton build.</summary>
[Payload(typeof(ProtonActionResult))]
[Command("re.product/proton.install", Summary = "Install a Proton build",
    Execution = CommandExecution.Standard,
    Description =
        "Installs a pinned catalog id or an explicit archive URL with a pinned SHA-512. The "
        + "archive is verified, extracted under Steam's compatibilitytools.d and recorded as "
        + "managed. Use 'latest' with --provider and --channel to select the newest offer.",
    Examples = new[]
    {
        "rl proton install ge-proton-11-16 --yes",
        "rl proton install latest --provider proton-cachyos --channel preview --yes",
        "rl proton install custom --url https://example/proton.tar.gz --sha512 <128 hex> --yes",
    })]
public sealed class ProtonInstallCommand(IProtonOperations service)
    : ProductCommand<IProtonOperations, ProtonInstallInput>(service, "proton.install");

/// <summary>Input for installing a Proton build.</summary>
public sealed record ProtonInstallInput(
    [property: Argument("id", help: "Catalog id or a custom managed id.")]
    string Id,
    [property: Option("--url", help: "Archive URL; omit to use the pinned catalog entry.")]
    string? Url = null,
    [property: Option("--sha512", help: "Archive SHA-512 (128 hex) for a custom URL.")]
    string? Sha512 = null,
    [property: Option("--folder", help: "Destination folder under compatibilitytools.d.")]
    string? Folder = null,
    [property: Option("--tool-version", help: "Version label; defaults to the id.")]
    string? Version = null,
    [property: Option("--provider", help: "Provider used when id is 'latest'.")]
    string? Provider = null,
    [property: Option("--channel", help: "Stable or preview channel used when id is 'latest'.")]
    string? Channel = null,
    [property: Flag("--replace", help: "Reinstall an existing folder.")]
    bool Replace = false,
    [property: Flag("--yes", help: "Download and write the Proton build.",
        Effect = ParamEffect.Process)]
    bool Yes = false);

/// <summary>Checks or applies updates for managed Proton builds.</summary>
[Payload(typeof(ProtonUpdateView))]
[Command("re.product/proton.update", Summary = "Update managed Proton builds",
    Execution = CommandExecution.Standard,
    Description =
        "Moves managed builds to the newest offer in their own provider and channel, removes the "
        + "old build after the replacement is installed, and migrates Steam mappings only while "
        + "Steam is closed. --check reports only; --all or --id selects entries. Applying needs --yes.",
    Examples = new[]
    {
        "rl proton update --all --check",
        "rl proton update --id ge-proton-11-16 --yes",
        "rl proton update --all --yes",
    })]
public sealed class ProtonUpdateCommand(IProtonOperations service)
    : ProductCommand<IProtonOperations, ProtonUpdateInput>(service, "proton.update");

/// <summary>Input for a Proton update check or apply.</summary>
public sealed record ProtonUpdateInput(
    [property: Option("--id", help: "Managed catalog id to update.")]
    string? Id = null,
    [property: Flag("--all", help: "Update every managed Proton build.")]
    bool All = false,
    [property: Flag("--check", help: "Only report; never download or write.")]
    bool Check = false,
    [property: Flag("--yes", help: "Apply the update.",
        Effect = ParamEffect.Process)]
    bool Yes = false);

/// <summary>Removes one managed Proton build.</summary>
[Payload(typeof(ProtonActionResult))]
[Command("re.product/proton.remove", Summary = "Remove a managed Proton build",
    Execution = CommandExecution.Standard,
    Description =
        "Deletes only a build this module installed and recorded. A user-installed compatibility "
        + "tool is never removed. If Steam still maps it, --clear-mapping removes those entries "
        + "first; Steam must be closed. Requires --yes.",
    Examples = new[] { "rl proton remove ge-proton-11-16 --yes",
        "rl proton remove ge-proton-11-16 --clear-mapping --yes" })]
public sealed class ProtonRemoveCommand(IProtonOperations service)
    : ProductCommand<IProtonOperations, ProtonRemoveInput>(service, "proton.remove");

/// <summary>Input for removing a managed build.</summary>
public sealed record ProtonRemoveInput(
    [property: Argument("id", help: "Managed catalog id.")] string Id,
    [property: Flag("--clear-mapping", help: "Clear Steam mappings that point at this tool.")]
    bool ClearMapping = false,
    [property: Flag("--yes", help: "Confirm deleting the tool directory.",
        Effect = ParamEffect.Delete)]
    bool Yes = false);

/// <summary>Lists installed Steam games and their compatibility mappings.</summary>
[Payload(typeof(ProtonGamesView))]
[Command("re.product/proton.games", Summary = "List Steam game mappings",
    Execution = CommandExecution.ReadOnly,
    Description =
        "Reads Steam's app manifests and config.vdf. Each row names the current per-app or global "
        + "compatibility tool; it does not prove the game launches with it.",
    Examples = new[] { "rl proton games", "rl proton games --json" })]
public sealed class ProtonGamesCommand(IProtonOperations service)
    : ProductCommand<IProtonOperations, ProtonGamesInput>(service, "proton.games");

/// <summary>Input for the Steam mapping listing.</summary>
public sealed record ProtonGamesInput();

/// <summary>Maps one Steam app to an installed Proton build.</summary>
[Payload(typeof(ProtonMappingBatchView))]
[Command("re.product/proton.use", Summary = "Map a Proton build to a Steam game",
    Execution = CommandExecution.Standard,
    Description =
        "Writes each app's CompatToolMapping entry in Steam's config.vdf. Steam must be closed; "
        + "the writer backs up config.vdf and verifies the mapping after the atomic write. Without "
        + "--yes only previews.",
    Examples = new[]
    {
        "rl proton use 294100 GE-Proton11-16 --yes",
        "rl proton use 294100,413150 GE-Proton11-16 --yes",
    })]
public sealed class ProtonUseCommand(IProtonOperations service)
    : ProductCommand<IProtonOperations, ProtonUseInput>(service, "proton.use");

/// <summary>Input for mapping one app.</summary>
public sealed record ProtonUseInput(
    [property: Argument("app", help: "Steam app id(s) or installed game name(s), comma-separated.")] string App,
    [property: Argument("tool", help: "Installed Proton folder, mapping name or catalog id.")]
    string Tool,
    [property: Flag("--yes", help: "Write the mapping; Steam must be closed.",
        Effect = ParamEffect.Write)]
    bool Yes = false);

/// <summary>Sets or clears Steam's global compatibility default.</summary>
[Payload(typeof(ProtonMappingResult))]
[Command("re.product/proton.default", Summary = "Set the global Proton default",
    Execution = CommandExecution.Standard,
    Description =
        "Writes CompatToolMapping.\"0\" in Steam's config.vdf. Use 'none' to clear the global "
        + "mapping. Steam must be closed; without --yes only previews.",
    Examples = new[]
    {
        "rl proton default GE-Proton11-16 --yes",
        "rl proton default none --yes",
    })]
public sealed class ProtonDefaultCommand(IProtonOperations service)
    : ProductCommand<IProtonOperations, ProtonDefaultInput>(service, "proton.default");

/// <summary>Input for the global default.</summary>
public sealed record ProtonDefaultInput(
    [property: Argument("tool", help: "Installed tool, mapping name, catalog id or 'none'.")]
    string Tool,
    [property: Flag("--yes", help: "Write the mapping; Steam must be closed.",
        Effect = ParamEffect.Write)]
    bool Yes = false);

/// <summary>Removes one app's per-app mapping and lets Steam fall back.</summary>
[Payload(typeof(ProtonMappingBatchView))]
[Command("re.product/proton.reset", Summary = "Clear a Steam game mapping",
    Execution = CommandExecution.Standard,
    Description =
        "Removes each app's CompatToolMapping entry so Steam uses its global default. Steam must "
        + "be closed; without --yes only previews.",
    Examples = new[]
    {
        "rl proton reset 294100 --yes",
        "rl proton reset 294100,413150 --yes",
    })]
public sealed class ProtonResetCommand(IProtonOperations service)
    : ProductCommand<IProtonOperations, ProtonResetInput>(service, "proton.reset");

/// <summary>Input for clearing a per-app mapping.</summary>
public sealed record ProtonResetInput(
    [property: Argument("app", help: "Steam app id(s) or installed game name(s), comma-separated.")] string App,
    [property: Flag("--yes", help: "Write the change; Steam must be closed.",
        Effect = ParamEffect.Write)]
    bool Yes = false);

/// <summary>Shows or edits launch options for one or more Steam games.</summary>
[Payload(typeof(ProtonLaunchOptionsBatchView))]
[Command("re.product/proton.options", Summary = "Show or edit Steam launch options",
    Execution = CommandExecution.Standard,
    Description =
        "Reads localconfig.vdf for one or more comma-separated app ids or game names. With "
        + "--options it previews a replacement, --clear previews removal, and --yes writes the "
        + "string atomically after backing up localconfig.vdf. Steam must be closed for a write.",
    Examples = new[]
    {
        "rl proton options 294100",
        "rl proton options 294100,413150 --options '-force-vulkan' --yes",
        "rl proton options 294100 --clear --yes",
    })]
public sealed class ProtonOptionsCommand(IProtonOperations service)
    : ProductCommand<IProtonOperations, ProtonOptionsInput>(service, "proton.options");

/// <summary>Input for Steam launch options.</summary>
public sealed record ProtonOptionsInput(
    [property: Argument("app", help: "Steam app id(s) or installed game name(s), comma-separated.")]
    string App,
    [property: Option("--options", help: "Replacement launch-option string; omit to read.")]
    string? Options = null,
    [property: Option("--user", help: "Steam user id; defaults to the newest localconfig.vdf.")]
    string? User = null,
    [property: Flag("--clear", help: "Remove the launch-option string; needs --yes.")]
    bool Clear = false,
    [property: Flag("--yes", help: "Write the change; Steam must be closed.",
        Effect = ParamEffect.Write)]
    bool Yes = false);

/// <summary>Registers the Proton commands.</summary>
public static class ProtonCommandRegistration
{
    /// <summary>Adds every Proton command to the plugin.</summary>
    public static void AddProtonCommands(this IPluginBuilder builder)
    {
        builder.AddCommand<ProtonListCommand, ProtonListInput, ProductCommandResult>();
        builder.AddCommand<ProtonCatalogCommand, ProtonCatalogInput, ProductCommandResult>();
        builder.AddCommand<ProtonInstallCommand, ProtonInstallInput, ProductCommandResult>();
        builder.AddCommand<ProtonUpdateCommand, ProtonUpdateInput, ProductCommandResult>();
        builder.AddCommand<ProtonRemoveCommand, ProtonRemoveInput, ProductCommandResult>();
        builder.AddCommand<ProtonGamesCommand, ProtonGamesInput, ProductCommandResult>();
        builder.AddCommand<ProtonUseCommand, ProtonUseInput, ProductCommandResult>();
        builder.AddCommand<ProtonDefaultCommand, ProtonDefaultInput, ProductCommandResult>();
        builder.AddCommand<ProtonResetCommand, ProtonResetInput, ProductCommandResult>();
        builder.AddCommand<ProtonOptionsCommand, ProtonOptionsInput, ProductCommandResult>();
    }
}

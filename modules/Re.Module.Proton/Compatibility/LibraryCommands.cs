using Re.Abi;
using Re.Contracts.Commands;
using Re.Product;

namespace Re.Module.Proton.Compatibility;

/// <summary>Registers the managed compatibility commands on the shared <c>library</c> group.</summary>
public static class CompatibilityCommandRegistration
{
    /// <summary>Adds runner, prefix and component commands.</summary>
    public static void AddCompatibilityLibraryCommands(this IPluginBuilder builder)
    {
        builder.AddCommand<
            LibraryRunnerListCommand, LibraryRunnerListInput, ProductCommandResult>();
        builder.AddCommand<
            LibraryRunnerCatalogCommand, LibraryRunnerCatalogInput, ProductCommandResult>();
        builder.AddCommand<
            LibraryRunnerUpdateCommand, LibraryRunnerUpdateInput, ProductCommandResult>();
        builder.AddCommand<
            LibraryRunnerInstallCommand, LibraryRunnerInstallInput, ProductCommandResult>();
        builder.AddCommand<
            LibraryRunnerRemoveCommand, LibraryRunnerRemoveInput, ProductCommandResult>();
        builder.AddCommand<
            LibraryPrefixInitCommand, LibraryPrefixInitInput, ProductCommandResult>();
        builder.AddCommand<
            LibraryPrefixWinetricksCommand, LibraryPrefixWinetricksInput,
            ProductCommandResult>();
        builder.AddCommand<
            LibraryPrefixWinecfgCommand, LibraryPrefixWinecfgInput, ProductCommandResult>();
        builder.AddCommand<
            LibraryPrefixRegeditCommand, LibraryPrefixRegeditInput, ProductCommandResult>();
        builder.AddCommand<
            LibraryComponentListCommand, LibraryComponentListInput, ProductCommandResult>();
        builder.AddCommand<
            LibraryComponentInstallCommand, LibraryComponentInstallInput,
            ProductCommandResult>();
        builder.AddCommand<
            LibraryComponentRemoveCommand, LibraryComponentRemoveInput, ProductCommandResult>();
        builder.AddCommand<
            LibraryComponentApplyCommand, LibraryComponentApplyInput, ProductCommandResult>();
        builder.AddCommand<
            LibraryComponentRevertCommand, LibraryComponentRevertInput, ProductCommandResult>();
        builder.AddCommand<
            LibraryComponentStatusCommand, LibraryComponentStatusInput, ProductCommandResult>();
    }
}

/// <summary>Lists runners discovered on this machine.</summary>
[Payload(typeof(LibraryRunnerList))]
[Command("re.product/library.runner.list", Summary = "List discovered runners", Execution = CommandExecution.ReadOnly,
    Description =
        "Reports system Wine, Steam Proton, Lutris Wine and common wrappers/emulators found on "
        + "PATH. Discovery only stats files; it never starts or downloads a runner.",
    Examples = new[] { "rl library runner list", "rl library runner list --json" })]
public sealed class LibraryRunnerListCommand(ICompatibilityOperations service)
    : ProductCommand<ICompatibilityOperations, LibraryRunnerListInput>(service, "library.runner.list");

/// <summary>Input for runner discovery.</summary>
public sealed record LibraryRunnerListInput();

/// <summary>Lists the pinned runner catalog.</summary>
[Payload(typeof(RunnerCatalog))]
[Command("re.product/library.runner.catalog", Summary = "List runner catalog", Execution = CommandExecution.ReadOnly,
    Description = "Shows the Wine-GE/Proton-GE offers pinned to this module build.",
    Examples = new[] { "rl library runner catalog", "rl library runner catalog --json" })]
public sealed class LibraryRunnerCatalogCommand(ICompatibilityOperations service)
    : ProductCommand<ICompatibilityOperations, LibraryRunnerCatalogInput>(
        service, "library.runner.catalog");

/// <summary>Input for the runner catalog.</summary>
public sealed record LibraryRunnerCatalogInput();

/// <summary>Checks or applies catalog updates for managed runners.</summary>
[Payload(typeof(RunnerUpdateResult))]
[Command("re.product/library.runner.update", Summary = "Update managed runners", Execution = CommandExecution.Standard,
    Description =
        "Compares installed managed runners with the pinned catalog. --check reports only; "
        + "--all updates every matching runner, --id one runner. Applying needs --yes.",
    Examples = new[]
    {
        "rl library runner update --all --check",
        "rl library runner update --id proton-ge-11-16 --yes",
    })]
public sealed class LibraryRunnerUpdateCommand(ICompatibilityOperations service)
    : ProductCommand<ICompatibilityOperations, LibraryRunnerUpdateInput>(
        service, "library.runner.update");

/// <summary>Input for a runner update check or apply.</summary>
public sealed record LibraryRunnerUpdateInput(
    [property: Option("--id", help: "Managed runner id to update.")]
    string? Id = null,
    [property: Flag("--all", help: "Update every installed managed runner.")]
    bool All = false,
    [property: Flag("--check", help: "Only report; never download or write.")]
    bool Check = false,
    [property: Flag("--yes", help: "Apply the update.",
        Effect = ParamEffect.Process)]
    bool Yes = false);

/// <summary>Downloads and installs a managed Wine or Proton runner.</summary>
[Payload(typeof(ManagedRunnerActionResult))]
[Command("re.product/library.runner.install", Summary = "Install a managed runner", Execution = CommandExecution.Standard,
    Description =
        "Installs a pinned catalog entry by id, or a custom archive with --url plus exactly one "
        + "of --sha256/--sha512. The archive is extracted under the managed runner root and the "
        + "record is written only after the executable is found. Without --yes only previews.",
    Examples = new[]
    {
        "rl library runner install wine-ge-8-26 --yes",
        "rl library runner install custom-wine --kind wine --url https://example/wine.tar.xz --sha256 <64 hex> --yes",
    })]
public sealed class LibraryRunnerInstallCommand(ICompatibilityOperations service)
    : ProductCommand<ICompatibilityOperations, LibraryRunnerInstallInput>(
        service, "library.runner.install");

/// <summary>Input for installing a managed runner.</summary>
public sealed record LibraryRunnerInstallInput(
    [property: Argument("id", help: "Catalog id or a custom managed runner id.")]
    string Id,
    [property: Option("--kind", help: "wine or proton; required for a custom URL.")]
    string? Kind = null,
    [property: Option("--url", help: "Archive URL; omit to use the pinned catalog entry.")]
    string? Url = null,
    [property: Option("--sha256", help: "Archive SHA-256 (64 hex) for a custom URL.")]
    string? Sha256 = null,
    [property: Option("--sha512", help: "Archive SHA-512 (128 hex) for a custom URL.")]
    string? Sha512 = null,
    [property: Option("--runner-version", help: "Version label; defaults to the archive root name.")]
    string? Version = null,
    [property: Flag("--replace", help: "Reinstall an existing managed id.")]
    bool Replace = false,
    [property: Flag("--yes", help: "Download and write the runner.",
        Effect = ParamEffect.Process)]
    bool Yes = false);

/// <summary>Removes one managed runner.</summary>
[Payload(typeof(ManagedRunnerActionResult))]
[Command("re.product/library.runner.remove", Summary = "Remove a managed runner", Execution = CommandExecution.Standard,
    Description =
        "Deletes the managed runner directory and record. Profiles that still reference it are "
        + "refused unless --force is passed. Discovery-only runners are never touched.",
    Examples = new[] { "rl library runner remove wine-ge-8-26 --yes" })]
public sealed class LibraryRunnerRemoveCommand(ICompatibilityOperations service)
    : ProductCommand<ICompatibilityOperations, LibraryRunnerRemoveInput>(
        service, "library.runner.remove");

/// <summary>Input for removing a managed runner.</summary>
public sealed record LibraryRunnerRemoveInput(
    [property: Argument("id", help: "Managed runner id.")] string Id,
    [property: Flag("--yes", help: "Confirm deleting the runner directory.",
        Effect = ParamEffect.Delete)]
    bool Yes = false,
    [property: Flag("--force", help: "Remove even when a profile references the runner.")]
    bool Force = false);

/// <summary>Initializes the Wine prefix of one profile.</summary>
[Payload(typeof(LocalGameActionResult))]
[Command("re.product/library.prefix.init", Summary = "Initialize a Wine prefix", Execution = CommandExecution.Standard,
    Description =
        "Runs wineboot -u for a wine profile and waits for it to finish. The prefix directory is "
        + "created when missing; other runner kinds own their own prefix lifecycle.",
    Examples = new[]
    {
        "rl library prefix init skyrim --profile default --yes",
    })]
public sealed class LibraryPrefixInitCommand(ICompatibilityOperations service)
    : ProductCommand<ICompatibilityOperations, LibraryPrefixInitInput>(service, "library.prefix.init");

/// <summary>Input for initializing a Wine prefix.</summary>
public sealed record LibraryPrefixInitInput(
    [property: Argument("id", help: "Local game id.")] string Id,
    [property: Option("--profile", help: "Launch profile id; defaults to the default profile.")]
    string? Profile = null,
    [property: Flag("--yes", help: "Actually run wineboot; without it only preview.",
        Effect = ParamEffect.Process)]
    bool Yes = false);

/// <summary>Runs winetricks against one game's Wine prefix.</summary>
[Payload(typeof(PrefixToolResult))]
[Command("re.product/library.prefix.winetricks", Summary = "Run winetricks in a prefix", Execution = CommandExecution.Standard,
    Description =
        "Runs the discovered winetricks (or RL_WINETRICKS) with the profile prefix and waits for "
        + "it to finish. Only wine profiles are supported; winetricks may download and install "
        + "components into the prefix, so --yes is required. Verbs are passed as arguments, not "
        + "through a shell.",
    Examples = new[]
    {
        "rl library prefix winetricks skyrim corefonts --yes",
        "rl library prefix winetricks skyrim 'dotnet48 vcrun2019' --yes",
    })]
public sealed class LibraryPrefixWinetricksCommand(ICompatibilityOperations service)
    : ProductCommand<ICompatibilityOperations, LibraryPrefixWinetricksInput>(
        service, "library.prefix.winetricks");

/// <summary>Input for running winetricks.</summary>
public sealed record LibraryPrefixWinetricksInput(
    [property: Argument("id", help: "Local game id.")] string Id,
    [property: Argument("verbs", help: "Winetricks verb(s), quoted when more than one.")]
    string Verbs,
    [property: Option("--profile", help: "Launch profile id; defaults to the default profile.")]
    string? Profile = null,
    [property: Flag("--yes", help: "Run winetricks; without it only preview.",
        Effect = ParamEffect.Process)]
    bool Yes = false);

/// <summary>Starts winecfg for one game's prefix.</summary>
[Payload(typeof(PrefixToolResult))]
[Command("re.product/library.prefix.winecfg", Summary = "Open winecfg for a prefix", Execution = CommandExecution.Standard,
    Description =
        "Starts winecfg with the profile prefix and returns its process id. The profile must "
        + "have an initialized prefix; --yes starts the GUI.",
    Examples = new[] { "rl library prefix winecfg skyrim --yes" })]
public sealed class LibraryPrefixWinecfgCommand(ICompatibilityOperations service)
    : ProductCommand<ICompatibilityOperations, LibraryPrefixWinecfgInput>(
        service, "library.prefix.winecfg");

/// <summary>Input for starting winecfg.</summary>
public sealed record LibraryPrefixWinecfgInput(
    [property: Argument("id", help: "Local game id.")] string Id,
    [property: Option("--profile", help: "Launch profile id; defaults to the default profile.")]
    string? Profile = null,
    [property: Flag("--yes", help: "Start winecfg; without it only preview.",
        Effect = ParamEffect.Process)]
    bool Yes = false);

/// <summary>Starts regedit for one game's prefix.</summary>
[Payload(typeof(PrefixToolResult))]
[Command("re.product/library.prefix.regedit", Summary = "Open regedit for a prefix", Execution = CommandExecution.Standard,
    Description =
        "Starts regedit with the profile prefix and returns its process id. --file imports one "
        + "registry file. The profile must have an initialized prefix; --yes starts the GUI.",
    Examples = new[]
    {
        "rl library prefix regedit skyrim --yes",
        "rl library prefix regedit skyrim --file ~/settings.reg --yes",
    })]
public sealed class LibraryPrefixRegeditCommand(ICompatibilityOperations service)
    : ProductCommand<ICompatibilityOperations, LibraryPrefixRegeditInput>(
        service, "library.prefix.regedit");

/// <summary>Input for starting regedit.</summary>
public sealed record LibraryPrefixRegeditInput(
    [property: Argument("id", help: "Local game id.")] string Id,
    [property: Option("--profile", help: "Launch profile id; defaults to the default profile.")]
    string? Profile = null,
    [property: Option("--file", help: "Optional .reg file to import.")]
    string? File = null,
    [property: Flag("--yes", help: "Start regedit; without it only preview.",
        Effect = ParamEffect.Process)]
    bool Yes = false);

/// <summary>Lists pinned DXVK/VKD3D offers and managed component downloads.</summary>
[Payload(typeof(ComponentListResult))]
[Command("re.product/library.component.list", Summary = "List DXVK/VKD3D components", Execution = CommandExecution.ReadOnly,
    Description =
        "Shows the pinned DXVK and VKD3D-Proton catalog plus any component archives already "
        + "downloaded under the managed component root.",
    Examples = new[] { "rl library component list", "rl library component list --json" })]
public sealed class LibraryComponentListCommand(ICompatibilityOperations service)
    : ProductCommand<ICompatibilityOperations, LibraryComponentListInput>(
        service, "library.component.list");

/// <summary>Input for the component catalog and installed set.</summary>
public sealed record LibraryComponentListInput(
    [property: Option("--channel", help: "Only stable, preview or legacy offers.")]
    string? Channel = null);

/// <summary>Downloads and verifies a pinned DXVK or VKD3D-Proton archive.</summary>
[Payload(typeof(ManagedComponentActionResult))]
[Command("re.product/library.component.install", Summary = "Install a component archive", Execution = CommandExecution.Standard,
    Description =
        "Resolves a catalog id or kind (dxvk, vkd3d), downloads and verifies the pinned archive, "
        + "and extracts its DLLs under the managed component root. Without --yes only previews.",
    Examples = new[]
    {
        "rl library component install dxvk --yes",
        "rl library component install vkd3d-proton-3.1 --yes",
    })]
public sealed class LibraryComponentInstallCommand(ICompatibilityOperations service)
    : ProductCommand<ICompatibilityOperations, LibraryComponentInstallInput>(
        service, "library.component.install");

/// <summary>Input for installing a managed component.</summary>
public sealed record LibraryComponentInstallInput(
    [property: Argument("id", help: "Catalog id or kind: dxvk, vkd3d.")]
    string Id,
    [property: Option("--channel", help: "Stable or preview offer when id is a kind.")]
    string? Channel = null,
    [property: Flag("--replace", help: "Reinstall an existing component id.")]
    bool Replace = false,
    [property: Flag("--yes", help: "Download and write the component.",
        Effect = ParamEffect.Process)]
    bool Yes = false);

/// <summary>Removes one downloaded managed component; prefix copies are independent.</summary>
[Payload(typeof(ManagedComponentActionResult))]
[Command("re.product/library.component.remove", Summary = "Remove a managed component", Execution = CommandExecution.Standard,
    Description =
        "Deletes the managed component archive and extracted files. Prefixes that already "
        + "received the DLLs keep their copies and backups until reverted separately.",
    Examples = new[] { "rl library component remove dxvk-3.2 --yes" })]
public sealed class LibraryComponentRemoveCommand(ICompatibilityOperations service)
    : ProductCommand<ICompatibilityOperations, LibraryComponentRemoveInput>(
        service, "library.component.remove");

/// <summary>Input for removing a managed component.</summary>
public sealed record LibraryComponentRemoveInput(
    [property: Argument("id", help: "Managed component id.")] string Id,
    [property: Flag("--yes", help: "Confirm deleting the component directory.",
        Effect = ParamEffect.Delete)]
    bool Yes = false);

/// <summary>Copies a managed DXVK/VKD3D set into a profile prefix and sets DLL overrides.</summary>
[Payload(typeof(ManagedComponentActionResult))]
[Command("re.product/library.component.apply", Summary = "Apply a component to a prefix", Execution = CommandExecution.Standard,
    Description =
        "Copies the selected component into an initialized prefix, backing up existing DLLs, "
        + "and sets native DLL overrides on the profile. The change is reversible with "
        + "'library component revert'. Without --yes only previews.",
    Examples = new[]
    {
        "rl library component apply skyrim dxvk --yes",
        "rl library component apply skyrim vkd3d --component vkd3d-proton-3.1 --yes",
    })]
public sealed class LibraryComponentApplyCommand(ICompatibilityOperations service)
    : ProductCommand<ICompatibilityOperations, LibraryComponentApplyInput>(
        service, "library.component.apply");

/// <summary>Input for applying a component to a game prefix.</summary>
public sealed record LibraryComponentApplyInput(
    [property: Argument("id", help: "Local game id.")] string Id,
    [property: Argument("kind", help: "Component kind: dxvk or vkd3d.")]
    string Kind,
    [property: Option("--profile", help: "Launch profile id; defaults to the default profile.")]
    string? Profile = null,
    [property: Option("--component", help: "Exact managed component id; defaults to the newest.")]
    string? Component = null,
    [property: Flag("--yes", help: "Copy DLLs and update the profile.",
        Effect = ParamEffect.Write)]
    bool Yes = false);

/// <summary>Restores the DLL backups and profile overrides for one component.</summary>
[Payload(typeof(ManagedComponentActionResult))]
[Command("re.product/library.component.revert", Summary = "Revert a prefix component", Execution = CommandExecution.Standard,
    Description =
        "Restores the DLLs that were present before the component was applied, removes files "
        + "Rook created and restores the profile's DLL overrides. Requires --yes.",
    Examples = new[] { "rl library component revert skyrim dxvk --yes" })]
public sealed class LibraryComponentRevertCommand(ICompatibilityOperations service)
    : ProductCommand<ICompatibilityOperations, LibraryComponentRevertInput>(
        service, "library.component.revert");

/// <summary>Input for reverting a prefix component.</summary>
public sealed record LibraryComponentRevertInput(
    [property: Argument("id", help: "Local game id.")] string Id,
    [property: Argument("kind", help: "Component kind: dxvk or vkd3d.")]
    string Kind,
    [property: Option("--profile", help: "Launch profile id; defaults to the default profile.")]
    string? Profile = null,
    [property: Flag("--yes", help: "Restore DLLs and profile overrides.",
        Effect = ParamEffect.Delete)]
    bool Yes = false);

/// <summary>Reports the components and DLL overrides recorded in a profile prefix.</summary>
[Payload(typeof(PrefixComponentStatus))]
[Command("re.product/library.component.status", Summary = "Show prefix components", Execution = CommandExecution.ReadOnly,
    Description =
        "Reads the prefix manifest and reports installed DXVK/VKD3D versions, their file counts "
        + "and the profile's DLL overrides. It never starts Wine or writes files.",
    Examples = new[] { "rl library component status skyrim" })]
public sealed class LibraryComponentStatusCommand(ICompatibilityOperations service)
    : ProductCommand<ICompatibilityOperations, LibraryComponentStatusInput>(
        service, "library.component.status");

/// <summary>Input for prefix component status.</summary>
public sealed record LibraryComponentStatusInput(
    [property: Argument("id", help: "Local game id.")] string Id,
    [property: Option("--profile", help: "Launch profile id; defaults to the default profile.")]
    string? Profile = null);


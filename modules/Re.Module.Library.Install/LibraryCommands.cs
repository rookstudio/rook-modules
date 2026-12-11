using Re.Abi;
using Re.Contracts.Commands;
using Re.Product;

namespace Re.Module.Library.Install;

/// <summary>Registers the installer commands on the shared <c>library</c> group.</summary>
public static class InstallCommandRegistration
{
    /// <summary>Adds the installer commands.</summary>
    public static void AddInstallLibraryCommands(this IPluginBuilder builder)
    {
        builder.AddCommand<
            LibraryInstallPlanCommand, LibraryInstallPlanInput, ProductCommandResult>();
        builder.AddCommand<
            LibraryInstallRunCommand, LibraryInstallRunInput, ProductCommandResult>();
        builder.AddCommand<
            LibraryInstallStatusCommand, LibraryInstallStatusInput, ProductCommandResult>();
        builder.AddCommand<
            LibraryInstallRepairCommand, LibraryInstallRepairInput, ProductCommandResult>();
        builder.AddCommand<
            LibraryInstallUninstallCommand, LibraryInstallUninstallInput, ProductCommandResult>();
        builder.AddCommand<
            LibraryInstallVerifyCommand, LibraryInstallVerifyInput, ProductCommandResult>();
    }
}
/// <summary>Plans a local installer recipe without changing files.</summary>
[Command("re.product/library.install.plan", Summary = "Plan an installer recipe",
    PayloadType = "LibraryInstallPlan", Execution = CommandExecution.ReadOnly,
    Description =
        "Reads a JSON or supported YAML recipe and reports stages, sources, bytes and irreversible "
        + "steps. Planning creates no directory, downloads nothing and writes no file.",
    Examples = new[]
    {
        "rl library install plan ~/Recipes/example.yaml",
        "rl library install plan recipe.json --install-dir ~/Games/Example",
    })]
public sealed class LibraryInstallPlanCommand(IInstallOperations service)
    : ProductCommand<IInstallOperations, LibraryInstallPlanInput>(
        service, "library.install.plan");

/// <summary>Input for planning an installer.</summary>
public sealed record LibraryInstallPlanInput(
    [property: Argument("recipe", help: "Path to a JSON, YAML or YML installer recipe.")]
    string Recipe,
    [property: Option("--install-dir", help: "Target directory; defaults under RL_LIBRARY_ROOT.")]
    string? InstallDir = null);

/// <summary>Runs a local installer recipe after explicit consent.</summary>
[Command("re.product/library.install.run", Summary = "Run an installer recipe",
    PayloadType = "LibraryInstallResult", Execution = CommandExecution.Standard,
    Description =
        "Validates every path, verifies every download, and executes stages in order. Without "
        + "--yes only previews. The install root must be empty or already carry this recipe's "
        + "journal. A successful recipe can create the game entry it describes.",
    Examples = new[]
    {
        "rl library install run ~/Recipes/example.yaml --yes",
        "rl library install run recipe.json --install-dir ~/Games/Example --yes",
    })]
public sealed class LibraryInstallRunCommand(IInstallOperations service)
    : ProductCommand<IInstallOperations, LibraryInstallRunInput>(
        service, "library.install.run");

/// <summary>Input for running an installer.</summary>
public sealed record LibraryInstallRunInput(
    [property: Argument("recipe", help: "Path to a JSON, YAML or YML installer recipe.")]
    string Recipe,
    [property: Option("--install-dir", help: "Target directory; defaults under RL_LIBRARY_ROOT.")]
    string? InstallDir = null,
    [property: Flag("--yes", help: "Execute the plan and write files.",
        Effect = ParamEffect.Process)]
    bool Yes = false);

/// <summary>Shows the durable state of one installer recipe.</summary>
[Command("re.product/library.install.status", Summary = "Show installer status",
    PayloadType = "LibraryInstallStatus", Execution = CommandExecution.ReadOnly,
    Description = "Reads the install record and journal progress without changing anything.",
    Examples = new[] { "rl library install status example" })]
public sealed class LibraryInstallStatusCommand(IInstallOperations service)
    : ProductCommand<IInstallOperations, LibraryInstallStatusInput>(
        service, "library.install.status");

/// <summary>Input for installer status.</summary>
public sealed record LibraryInstallStatusInput(
    [property: Argument("id", help: "Recipe id.")] string Id);

/// <summary>Resumes a failed installer at its recorded step.</summary>
[Command("re.product/library.install.repair", Summary = "Repair an installer",
    PayloadType = "LibraryInstallResult", Execution = CommandExecution.Standard,
    Description =
        "Resumes a failed or interrupted recipe at the recorded stage and step. The recipe must "
        + "still have the same content hash. Requires --yes and warns about irreversible stages.",
    Examples = new[] { "rl library install repair example --yes" })]
public sealed class LibraryInstallRepairCommand(IInstallOperations service)
    : ProductCommand<IInstallOperations, LibraryInstallRepairInput>(
        service, "library.install.repair");

/// <summary>Input for installer repair.</summary>
public sealed record LibraryInstallRepairInput(
    [property: Argument("id", help: "Recipe id.")] string Id,
    [property: Flag("--yes", help: "Resume the recorded plan and write files.",
        Effect = ParamEffect.Process)]
    bool Yes = false);

/// <summary>Removes only the paths an install recorded as owned.</summary>
[Command("re.product/library.install.uninstall", Summary = "Uninstall a recipe",
    PayloadType = "LibraryInstallUninstallResult", Execution = CommandExecution.Standard,
    Description =
        "Removes only the files and empty directories recorded in the install's ownership "
        + "manifest. Unowned siblings stay in place and are reported as kept; a symbolic link or "
        + "an escaping path refuses the whole operation. Without --yes it lists the paths it would "
        + "remove. A succeeded, failed or interrupted install can be removed; only an install "
        + "still marked running is refused, so repair that one first.",
    Examples = new[]
    {
        "rl library install uninstall example",
        "rl library install uninstall example --yes",
    })]
public sealed class LibraryInstallUninstallCommand(IInstallOperations service)
    : ProductCommand<IInstallOperations, LibraryInstallUninstallInput>(
        service, "library.install.uninstall");

/// <summary>Input for uninstalling an installed recipe.</summary>
public sealed record LibraryInstallUninstallInput(
    [property: Argument("id", help: "Recipe id.")] string Id,
    [property: Flag("--yes", help: "Remove the recorded owned paths.",
        Effect = ParamEffect.Process)]
    bool Yes = false);

/// <summary>Checks an installed recipe against its ownership manifest.</summary>
[Command("re.product/library.install.verify", Summary = "Verify an installed recipe",
    PayloadType = "LibraryInstallVerification", Execution = CommandExecution.ReadOnly,
    Description =
        "Reads the ownership manifest and checks every owned file for existence, size and its "
        + "recorded SHA-256. Reports missing, modified, unowned and unsafe paths without changing "
        + "anything. Execute and wine steps are reported as unverifiable instead of successful.",
    Examples = new[] { "rl library install verify example" })]
public sealed class LibraryInstallVerifyCommand(IInstallOperations service)
    : ProductCommand<IInstallOperations, LibraryInstallVerifyInput>(
        service, "library.install.verify");

/// <summary>Input for verifying an installed recipe.</summary>
public sealed record LibraryInstallVerifyInput(
    [property: Argument("id", help: "Recipe id.")] string Id);

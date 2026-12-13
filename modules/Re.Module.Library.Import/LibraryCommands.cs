using Re.Abi;
using Re.Contracts.Commands;
using Re.Product;

namespace Re.Module.Library.Import;

/// <summary>Registers the read-only import command on the shared <c>library</c> group.</summary>
public static class ImportCommandRegistration
{
    /// <summary>Adds the import command.</summary>
    public static void AddImportLibraryCommands(this IPluginBuilder builder) =>
        builder.AddCommand<LibraryImportCommand, LibraryImportInput, ProductCommandResult>();
}
/// <summary>Imports local recipes from another launcher or a Rook export.</summary>
[Payload(typeof(LibraryImportResult))]
[Command("re.product/library.import", Summary = "Import local games", Execution = CommandExecution.Standard,
    Description =
        "Finds local recipes without changing the source launcher. Sources are lutris, steam "
        + "(non-Steam shortcuts), steam-apps (installed Steam manifests), heroic, gog, epic "
        + "(Epic Games manifests), bottles, retroarch and rook (a file written by "
        + "'rl library export'). Import is additive: an "
        + "existing library id is skipped. Pass --yes to write; without it the command only previews.",
    Examples = new[]
    {
        "rl library import --from lutris",
        "rl library import --from steam --yes",
        "rl library import --from epic --yes",
        "rl library import --from heroic --yes",
        "rl library import --from retroarch --yes",
        "rl library import --from rook --file ~/rook-library.json --yes",
    })]
public sealed class LibraryImportCommand(IImportOperations service)
    : ProductCommand<IImportOperations, LibraryImportInput>(service, "library.import");

/// <summary>Input for importing local recipes.</summary>
public sealed record LibraryImportInput(
    [property: Option("--from", required: true, help:
        "Source: lutris, steam, steam-apps, heroic, gog, epic, bottles, retroarch or rook.")]
    string From,
    [property: Option("--file", help: "Source JSON file; required for --from rook.")]
    string? File = null,
    [property: Flag("--yes", help: "Write the imported recipes; without it only preview.",
        Effect = ParamEffect.Write)]
    bool Yes = false);

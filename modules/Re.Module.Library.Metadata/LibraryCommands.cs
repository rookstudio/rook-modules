using Re.Abi;
using Re.Contracts.Commands;
using Re.Product;

namespace Re.Module.Library.Metadata;

/// <summary>Registers the artwork and online-metadata commands on the shared <c>library</c>
/// group.</summary>
public static class MetadataCommandRegistration
{
    /// <summary>Adds the metadata commands.</summary>
    public static void AddMetadataLibraryCommands(this IPluginBuilder builder)
    {
        builder.AddCommand<
            LibraryArtworkCacheCommand, LibraryArtworkCacheInput, ProductCommandResult>();
        builder.AddCommand<
            LibraryMetadataFetchCommand, LibraryMetadataFetchInput, ProductCommandResult>();
    }
}
/// <summary>Copies current local artwork into Rook's managed cache.</summary>
[Command("re.product/library.artwork.cache", Summary = "Cache local artwork",
    PayloadType = "LibraryArtworkResult", Execution = CommandExecution.Standard,
    Description =
        "Copies logo, cover, banner, hero and icon paths into RL_LIBRARY_ARTWORK so the library "
        + "does not depend on another launcher's image files. Without --id every game is considered. "
        + "Without --yes only previews the source and destination paths.",
    Examples = new[]
    {
        "rl library artwork cache --id factorio",
        "rl library artwork cache --yes",
    })]
public sealed class LibraryArtworkCacheCommand(IMetadataOperations service)
    : ProductCommand<IMetadataOperations, LibraryArtworkCacheInput>(
        service, "library.artwork.cache");

/// <summary>Input for caching local artwork.</summary>
public sealed record LibraryArtworkCacheInput(
    [property: Option("--id", help: "Cache one game; omit to consider the whole library.")]
    string? Id = null,
    [property: Flag("--yes", help: "Copy the images into the managed cache.",
        Effect = ParamEffect.Write)]
    bool Yes = false);

/// <summary>Refreshes optional online metadata and artwork for one game.</summary>
[Command("re.product/library.metadata.fetch", Summary = "Fetch online metadata",
    PayloadType = "LibraryMetadataResult", Execution = CommandExecution.Standard,
    Description =
        "Fetches metadata and artwork through an ordered provider chain and fills only fields the "
        + "local record does not already declare, so manual values from 'rl library set' always win. "
        + "Providers are steam, igdb and steamgriddb; auto selects the configured ones. Without --yes "
        + "the command only lists the chain; artwork is stored in the managed artwork cache.",
    Examples = new[]
    {
        "rl library metadata fetch steam-app --provider auto --yes",
        "rl library metadata fetch demo --provider igdb,steam --yes",
        "rl library metadata fetch demo --provider steamgriddb --yes",
    })]
public sealed class LibraryMetadataFetchCommand(IMetadataOperations service)
    : ProductCommand<IMetadataOperations, LibraryMetadataFetchInput>(
        service, "library.metadata.fetch");

/// <summary>Input for an online metadata refresh.</summary>
public sealed record LibraryMetadataFetchInput(
    [property: Argument("id", help: "Local game id.")] string Id,
    [property: Option("--provider", help:
        "auto, or a comma-separated order of steam, igdb and steamgriddb.")]
    string Provider = "auto",
    [property: Flag("--yes", help: "Fetch and write metadata and artwork.",
        Effect = ParamEffect.Write)]
    bool Yes = false);

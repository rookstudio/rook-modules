using Re.Abi;
using Re.Contracts.Commands;
using Re.Product;

namespace Re.Module.Library;

/// <summary>One named collection as the CLI payload reads it, including empty collections and
/// every member in stored order.</summary>
public sealed record LibraryCollectionView(string Name, IReadOnlyList<string> Members);

/// <summary>Every user collection, including empty ones.</summary>
public sealed record LibraryCollectionList(
    IReadOnlyList<LibraryCollectionView> Collections,
    int Total);

/// <summary>Lists every named library collection with its members.</summary>
[Payload(typeof(LibraryCollectionList))]
[Command("re.product/library.collection.list", Summary = "List library collections",
    Execution = CommandExecution.ReadOnly,
    Description = "Lists every named user collection, including empty collections and their members.",
    Examples = new[] { "rl library collection list", "rl library collection list --json" })]
public sealed class LibraryCollectionListCommand(ILibraryOperations service)
    : ProductCommand<ILibraryOperations, LibraryCollectionListInput>(service, "library.collection.list");

/// <summary>Input for collection listing.</summary>
public sealed record LibraryCollectionListInput();

/// <summary>Creates an empty named collection.</summary>
[Payload(typeof(LibraryCollectionList))]
[Command("re.product/library.collection.add", Summary = "Create a library collection",
    Execution = CommandExecution.Standard,
    Description = "Creates an empty named collection. Names are case-insensitively unique.",
    Examples = new[] { "rl library collection add Favorites", "rl library collection add Co-op" })]
public sealed class LibraryCollectionAddCommand(ILibraryOperations service)
    : ProductCommand<ILibraryOperations, LibraryCollectionAddInput>(service, "library.collection.add");

/// <summary>Input for creating a collection.</summary>
public sealed record LibraryCollectionAddInput(
    [property: Argument("name", help: "Collection name, 1-128 characters.")]
    string Name);

/// <summary>Renames one collection while preserving its membership and order.</summary>
[Payload(typeof(LibraryCollectionList))]
[Command("re.product/library.collection.rename", Summary = "Rename a library collection",
    Execution = CommandExecution.Standard,
    Description = "Renames one named collection without changing its members.",
    Examples = new[] { "rl library collection rename Co-op 'With friends'" })]
public sealed class LibraryCollectionRenameCommand(ILibraryOperations service)
    : ProductCommand<ILibraryOperations, LibraryCollectionRenameInput>(service, "library.collection.rename");

/// <summary>Input for renaming a collection.</summary>
public sealed record LibraryCollectionRenameInput(
    [property: Argument("name", help: "Existing collection name.")] string Name,
    [property: Argument("new-name", help: "New collection name.")] string NewName);

/// <summary>Deletes one collection; its games and overlay stay untouched.</summary>
[Payload(typeof(LibraryCollectionList))]
[Command("re.product/library.collection.remove", Summary = "Delete a library collection",
    Execution = CommandExecution.Standard,
    Description = "Deletes the named collection only. The games and their overlay stay unchanged.",
    Examples = new[] { "rl library collection remove Co-op --yes" })]
public sealed class LibraryCollectionRemoveCommand(ILibraryOperations service)
    : ProductCommand<ILibraryOperations, LibraryCollectionRemoveInput>(
        service, "library.collection.remove");

/// <summary>Input for deleting a collection.</summary>
public sealed record LibraryCollectionRemoveInput(
    [property: Argument("name", help: "Collection name.")] string Name,
    [property: Flag("--yes", help: "Confirm deleting the collection.",
        Effect = ParamEffect.Delete)]
    bool Yes = false);

/// <summary>Adds or removes one game from a collection.</summary>
[Payload(typeof(LibraryCollectionList))]
[Command("re.product/library.collection.member", Summary = "Change collection membership",
    Execution = CommandExecution.Standard,
    Description =
        "Adds a game to a collection, or removes it with --remove. The game id may be a "
        + "canonical library id, a full game id or a known alias.",
    Examples = new[]
    {
        "rl library collection member Co-op eco:test",
        "rl library collection member Co-op eco:test --remove",
    })]
public sealed class LibraryCollectionMemberCommand(ILibraryOperations service)
    : ProductCommand<ILibraryOperations, LibraryCollectionMemberInput>(
        service, "library.collection.member");

/// <summary>Input for one membership change.</summary>
public sealed record LibraryCollectionMemberInput(
    [property: Argument("name", help: "Collection name.")] string Name,
    [property: Argument("id", help: "Library entry id or known alias.")] string Id,
    [property: Flag("--remove", help: "Remove the game instead of adding it.")] bool Remove = false);

/// <summary>Adds the collection commands to the shared library plugin.</summary>
public static class LibraryCollectionCommandRegistration
{
    /// <summary>Registers the user collection listing and mutation commands.</summary>
    public static void AddLibraryCollectionCommands(this IPluginBuilder builder)
    {
        builder.AddCommand<LibraryCollectionListCommand, LibraryCollectionListInput, ProductCommandResult>();
        builder.AddCommand<LibraryCollectionAddCommand, LibraryCollectionAddInput, ProductCommandResult>();
        builder.AddCommand<LibraryCollectionRenameCommand, LibraryCollectionRenameInput, ProductCommandResult>();
        builder.AddCommand<LibraryCollectionRemoveCommand, LibraryCollectionRemoveInput, ProductCommandResult>();
        builder.AddCommand<LibraryCollectionMemberCommand, LibraryCollectionMemberInput, ProductCommandResult>();
    }
}

namespace Re.Module.Library.Metadata;

/// <summary>The result of caching local artwork or previewing what would be copied.</summary>
public sealed record LibraryArtworkResult(
    string Action,
    bool Preview,
    int Total,
    int Cached,
    int Skipped,
    IReadOnlyList<LibraryArtworkEntry> Entries,
    string? Detail);

/// <summary>One artwork role considered by the cache command.</summary>
public sealed record LibraryArtworkEntry(
    string Id,
    string Role,
    string? Source,
    string? CachedPath,
    string Status,
    string? Detail);

/// <summary>The result of an explicit online metadata refresh.</summary>
public sealed record LibraryMetadataResult(
    string Id,
    string Provider,
    bool Preview,
    bool Updated,
    IReadOnlyList<string> Fields,
    IReadOnlyList<LibraryArtworkEntry> Artwork,
    string? Detail);

/// <summary>An artwork cache or download failure with a stable command code.</summary>
internal sealed class LibraryArtworkException(string code, string message) : Exception(message)
{
    internal string Code { get; } = code;
}

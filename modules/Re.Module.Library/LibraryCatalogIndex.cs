namespace Re.Module.Library;

/// <summary>One catalog read plus its alias maps. Every lookup and surface edit resolves ids
/// against this snapshot so winning entries, losing aliases and short local ids agree.</summary>
internal sealed class LibraryCatalogIndex(
    IReadOnlyList<LibraryEntryView> entries,
    IReadOnlyDictionary<string, string> aliasLookup,
    IReadOnlyDictionary<string, string> aliasEntries)
{
    public IReadOnlyList<LibraryEntryView> Entries { get; } = entries;

    public IReadOnlyDictionary<string, string> AliasLookup { get; } = aliasLookup;

    public IReadOnlyDictionary<string, string> AliasEntries { get; } = aliasEntries;

    public LibraryEntryView? Find(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
            return null;
        return LibraryCatalog.Resolve(Entries, AliasLookup, token.Trim());
    }

    public string? CanonicalId(string? token) => Find(token)?.Id;

    /// <summary>Returns the canonical library entry id for a known game, or the trimmed token
    /// unchanged so an imported key for a missing game is never lost.</summary>
    public string CanonicalOrMissing(string token) => Find(token)?.Id ?? token.Trim();

    /// <summary>Every previous id that resolves to <paramref name="entry"/>: losing merged game
    /// ids and their short forms.</summary>
    public IReadOnlyList<string> AliasesOf(LibraryEntryView entry)
    {
        var aliases = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (token, canonical) in AliasLookup)
        {
            if (!canonical.Equals(entry.GameId, StringComparison.Ordinal))
                continue;
            if (!token.Equals(entry.Id, StringComparison.Ordinal)
                && !token.Equals(entry.GameId, StringComparison.Ordinal))
            {
                aliases.Add(token);
            }
        }

        foreach (var (token, canonical) in AliasEntries)
        {
            if (!canonical.Equals(entry.GameId, StringComparison.Ordinal))
                continue;
            if (!token.Equals(entry.Id, StringComparison.Ordinal)
                && !token.Equals(entry.GameId, StringComparison.Ordinal))
            {
                aliases.Add(token);
            }
        }

        return aliases.OrderBy(alias => alias, StringComparer.Ordinal).ToArray();
    }
}

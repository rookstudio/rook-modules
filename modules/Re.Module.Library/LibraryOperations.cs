using Re.Abi;
using Re.Application;
using Re.Application.Launching;
using Re.Kernel.Contracts;
using Re.Module.Sdk;
using Re.Product;

namespace Re.Module.Library;

internal sealed partial class LibraryOperations(
    LibraryCatalog catalog,
    LibraryOverlayRepository overlay,
    LaunchWorkflow? launchWorkflow,
    IPlayStats? playStats,
    IManagedProcessHost? managedProcesses)
    : ILibraryOperations
{
    public async Task<ProductCommandResult> ExecuteAsync(
        string operation,
        object input,
        IExecutionContext context,
        CancellationToken ct)
    {
        try
        {
            return (operation, input) switch
            {
                ("library.list", LibraryListInput value) => await ListAsync(value, ct)
                    .ConfigureAwait(false),
                ("library.show", LibraryShowInput value) => await ShowAsync(value, ct)
                    .ConfigureAwait(false),
                ("library.organize", LibraryOrganizeInput value) => await OrganizeAsync(value, ct)
                    .ConfigureAwait(false),
                ("library.play", LibraryPlayInput value) => await PlayAsync(value, ct)
                    .ConfigureAwait(false),
                ("library.running", LibraryRunningInput) => await RunningAsync(ct)
                    .ConfigureAwait(false),
                ("library.sessions", LibrarySessionsInput value) => await SessionsAsync(value, ct)
                    .ConfigureAwait(false),
                ("library.stop", LibraryStopInput value) => await StopAsync(value, ct)
                    .ConfigureAwait(false),
                _ => ProductCommandResult.Failure(
                    $"Library operation '{operation}' is not available in this build."),
            };
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return ProductCommandResult.Failure(exception.Message);
        }
    }

    private async Task<ProductCommandResult> ListAsync(
        LibraryListInput input,
        CancellationToken ct)
    {
        if (input.Limit is <= 0)
            return ProductCommandResult.Refusal(
                LibraryErrors.Invalid, "--limit must be greater than zero.");
        if (input.Sort is { Length: > 0 } sort
            && sort.Trim().ToLowerInvariant() is not ("name" or "added" or "last-played"
                or "playtime" or "year"))
        {
            return ProductCommandResult.Refusal(
                LibraryErrors.Invalid,
                "Unknown --sort. Use name, added, last-played, playtime or year.");
        }

        var all = await catalog.ListAsync(input.Refresh, ct).ConfigureAwait(false);
        var filtered = all
            .Where(entry => Matches(entry, input))
            .ToArray();
        var sorted = SortEntries(filtered, input.Sort, input.Descending).ToArray();
        var limited = input.Limit is { } limit ? sorted.Take(limit).ToArray() : sorted;
        var fields = LibraryPresentation.EntryListFields(limited, filtered.Length);
        return new RichProductResult(
            true,
            fields,
            LibraryPresentation.EntryListView(limited),
            new LibraryEntryList(limited, filtered.Length));
    }

    private async Task<ProductCommandResult> ShowAsync(
        LibraryShowInput input,
        CancellationToken ct)
    {
        var entry = await catalog.FindAsync(input.Id.Trim(), ct).ConfigureAwait(false);
        if (entry is null)
        {
            return ProductCommandResult.Refusal(
                LibraryErrors.NotFound,
                $"No library entry matches '{input.Id}'.");
        }

        return new FetchProductResult(
            true,
            LibraryPresentation.EntryFields(entry),
            LibraryPresentation.EntryView(entry),
            new LibraryEntryDetail(entry));
    }

    private async Task<ProductCommandResult> OrganizeAsync(
        LibraryOrganizeInput input,
        CancellationToken ct)
    {
        var entry = await catalog.FindAsync(input.Id.Trim(), ct).ConfigureAwait(false);
        if (entry is null)
        {
            return ProductCommandResult.Refusal(
                LibraryErrors.NotFound,
                $"No library entry matches '{input.Id}'.");
        }

        await overlay.UpdateAsync(
            entry.GameId,
            current =>
            {
                var favorite = input.NoFavorite
                    ? false
                    : input.Favorite
                        ? true
                        : current?.Favorite;
                var hidden = input.NoHidden
                    ? false
                    : input.Hidden
                        ? true
                        : current?.Hidden;
                var sortName = input.ClearSortName
                    ? null
                    : input.SortName is { } requestedSort
                        ? Optional(requestedSort)
                        : current?.SortName;
                var categories = input.ClearCategories
                    ? null
                    : input.Categories is { } requestedCategories
                        ? ListOrNull(requestedCategories)
                        : current?.Categories;
                var tags = input.ClearTags
                    ? null
                    : input.Tags is { } requestedTags
                        ? ListOrNull(requestedTags)
                        : current?.Tags;
                var notes = input.ClearNotes
                    ? null
                    : input.Notes is { } requestedNotes
                        ? Optional(requestedNotes)
                        : current?.Notes;
                var artwork = input.ClearArtwork
                    ? null
                    : MergeArtwork(current?.Artwork, input);
                return new LibraryOverlayEntry(
                    entry.GameId,
                    favorite,
                    hidden,
                    sortName,
                    categories,
                    tags,
                    notes,
                    artwork,
                    DateTimeOffset.UtcNow);
            },
            ct).ConfigureAwait(false);
        catalog.Invalidate();

        var updated = await catalog.FindAsync(entry.GameId, ct).ConfigureAwait(false) ?? entry;
        return new FetchProductResult(
            true,
            LibraryPresentation.EntryFields(updated),
            LibraryPresentation.EntryView(updated),
            new LibraryEntryDetail(updated));
    }

    private static LibraryOverlayArtwork? MergeArtwork(
        LibraryOverlayArtwork? current,
        LibraryOrganizeInput input)
    {
        if (input.Logo is null && input.Cover is null && input.Banner is null
            && input.Hero is null && input.Icon is null)
        {
            return current;
        }

        return new LibraryOverlayArtwork(
            Optional(input.Logo) ?? current?.Logo,
            Optional(input.Cover) ?? current?.Cover,
            Optional(input.Banner) ?? current?.Banner,
            Optional(input.Hero) ?? current?.Hero,
            Optional(input.Icon) ?? current?.Icon);
    }

    private static bool Matches(LibraryEntryView entry, LibraryListInput input)
    {
        if (!string.IsNullOrWhiteSpace(input.Query))
        {
            var query = input.Query.Trim();
            if (!Contains(entry.Id, query)
                && !Contains(entry.Name, query)
                && !Contains(entry.Summary, query)
                && !Contains(entry.Notes, query))
            {
                return false;
            }
        }

        if (!MatchesList(entry.Categories, input.Category)
            || !MatchesList(entry.Tags, input.Tag)
            || !MatchesList(entry.Genres, input.Genre)
            || !MatchesValue(entry.Platform, input.Platform)
            || !MatchesValue(entry.Runner, input.Runner)
            || !MatchesValue(entry.RunnerKind, input.RunnerKind))
        {
            return false;
        }

        if (input.Favorite && !entry.Favorite)
            return false;
        if (input.Hidden && !entry.Hidden)
            return false;
        return input.IncludeHidden || input.Hidden || !entry.Hidden;
    }

    private static IReadOnlyList<LibraryEntryView> SortEntries(
        IReadOnlyList<LibraryEntryView> entries,
        string? sort,
        bool descending)
    {
        var ordered = (sort?.Trim().ToLowerInvariant()) switch
        {
            "added" => entries.OrderBy(entry => entry.AddedAt ?? DateTimeOffset.MinValue),
            "last-played" => entries.OrderBy(
                entry => entry.LastLaunchedAt ?? DateTimeOffset.MinValue),
            "playtime" => entries.OrderBy(entry => entry.PlaytimeSeconds),
            "year" => entries.OrderBy(entry => entry.Year ?? int.MinValue),
            _ => entries.OrderBy(entry => entry.SortName ?? entry.Name,
                StringComparer.OrdinalIgnoreCase),
        };
        return descending ? ordered.Reverse().ToArray() : ordered.ToArray();
    }

    private static bool Contains(string? value, string query) =>
        value is not null && value.Contains(query, StringComparison.OrdinalIgnoreCase);

    private static bool MatchesList(IReadOnlyList<string> values, string? query) =>
        string.IsNullOrWhiteSpace(query)
        || values.Any(value => value.Equals(query.Trim(), StringComparison.OrdinalIgnoreCase));

    private static bool MatchesValue(string? value, string? query) =>
        string.IsNullOrWhiteSpace(query)
        || (value is not null
            && value.Equals(query.Trim(), StringComparison.OrdinalIgnoreCase));

    private static string? Optional(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static IReadOnlyList<string>? ListOrNull(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var items = value
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToArray();
        return items.Length == 0 ? null : items;
    }
}

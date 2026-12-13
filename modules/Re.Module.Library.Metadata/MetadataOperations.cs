using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Re.Abi;
using Re.Application;
using Re.Application.Operations;
using Re.Module.Sdk;
using Re.Product;
using Re.Vocab.Core;

namespace Re.Module.Library.Metadata;

/// <summary>The optional artwork and online-metadata surface for local recipes.</summary>
public interface IMetadataOperations : IProductOperations;

/// <summary>Caches local artwork and fetches optional online metadata. It writes only through
/// the recipe authority and the managed artwork cache; manual values always win.</summary>
internal sealed class MetadataOperations(
    ILibraryRecipeAuthority repository,
    ModuleOptions options,
    LibraryArtworkCache artworkCache,
    HttpClient? http = null,
    ExtensionPointSlot<ILibraryMetadataProvider>? providerSlot = null) : IMetadataOperations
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
                ("library.artwork.cache", LibraryArtworkCacheInput value) =>
                    await ArtworkCacheAsync(value, ct).ConfigureAwait(false),
                ("library.metadata.fetch", LibraryMetadataFetchInput value) =>
                    await MetadataFetchAsync(value, ct).ConfigureAwait(false),
                _ => ProductCommandResult.Failure(
                    $"Metadata operation '{operation}' is not available in this build."),
            };
        }
        catch (LibraryArtworkException exception)
        {
            return ProductCommandResult.Refusal(exception.Code, exception.Message);
        }
        catch (LibraryExtensionException exception)
        {
            return ProductCommandResult.Refusal(exception.Code, exception.Message);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return ProductCommandResult.Failure(exception.Message);
        }
    }

    private static ProductCommandResult NotFound(string id) =>
        ProductCommandResult.Refusal(
            LocalGameErrors.NotFound, $"No local recipe has id '{id}'.");
    private async Task<ProductCommandResult> ArtworkCacheAsync(
        LibraryArtworkCacheInput input,
        CancellationToken ct)
    {
        IReadOnlyList<LocalGame> games;
        if (!string.IsNullOrWhiteSpace(input.Id))
        {
            var game = await repository.GetAsync(input.Id.Trim(), ct).ConfigureAwait(false);
            if (game is null)
                return NotFound(input.Id.Trim());
            games = [game];
        }
        else
        {
            games = await repository.ListAsync(ct).ConfigureAwait(false);
        }

        var entries = new List<LibraryArtworkEntry>();
        var cached = 0;
        var skipped = 0;
        foreach (var game in games)
        {
            if (input.Yes)
            {
                var (_, cacheEntries) = artworkCache.Cache(game);
                entries.AddRange(cacheEntries);
                cached += cacheEntries.Count(entry => entry.Status is "cached" or "reused");
                skipped += cacheEntries.Count(entry => entry.Status == "missing");
                if (cacheEntries.Any(entry => entry.Status is "cached" or "reused"))
                {
                    await repository.UpdateArtworkAsync(
                        game.Id,
                        ArtworkPatch(cacheEntries),
                        ct).ConfigureAwait(false);
                }
            }
            else
            {
                var preview = artworkCache.Preview(game);
                entries.AddRange(preview);
                cached += preview.Count(entry => entry.Status == "ready");
                skipped += preview.Count(entry => entry.Status == "missing");
            }
        }

        var rows = entries
            .Select(entry => new[]
            {
                ProductPresentation.Cell(entry.Id, Emphasis.Muted),
                ProductPresentation.Cell(entry.Role),
                ProductPresentation.Cell(
                    entry.Status,
                    entry.Status is "missing" or "failed"
                        ? Emphasis.Warning
                        : entry.Status is "cached" or "ready"
                            ? Emphasis.Positive
                            : Emphasis.Muted),
                ProductPresentation.Cell(entry.CachedPath ?? entry.Source ?? "—", Emphasis.Muted),
            })
            .ToArray();
        var fields = new List<ResultField>
        {
            new("Action", input.Yes ? "cache" : "preview"),
            new("Games", games.Count.ToString(CultureInfo.InvariantCulture)),
            new("Roles", entries.Count.ToString(CultureInfo.InvariantCulture)),
            new(input.Yes ? "Cached" : "Ready", cached.ToString(CultureInfo.InvariantCulture)),
            new("Skipped", skipped.ToString(CultureInfo.InvariantCulture)),
        };
        if (!input.Yes)
        {
            fields.Add(new ResultField(
                "Consent", "Re-run with --yes to copy these images into the managed cache."));
            fields.Add(new ResultField("Next", "rl library artwork cache --yes"));
        }
        else
        {
            fields.Add(new ResultField("Next", "rl library list"));
        }

        var detail = entries.Count == 0
            ? "No local artwork is configured on these games."
            : null;
        if (detail is not null)
            fields.Add(new ResultField("Detail", detail));
        var result = new LibraryArtworkResult(
            input.Yes ? "cache" : "preview",
            !input.Yes,
            games.Count,
            cached,
            skipped,
            entries,
            detail);
        return new RichProductResult(
            true,
            fields,
            new PresentationView(
            [
                new FieldsSection(
                    fields.Select(field => PresentedField.Of(field.Label, field.Value))
                        .ToArray())
                {
                    Title = input.Yes ? "Artwork cached" : "Artwork preview",
                },
                new TableSection(["Game", "Role", "Status", "Path"], rows)
                {
                    Title = "Artwork roles",
                },
            ]),
            result);
    }

    private async Task<ProductCommandResult> MetadataFetchAsync(
        LibraryMetadataFetchInput input,
        CancellationToken ct)
    {
        var id = input.Id.Trim();
        var game = await repository.GetAsync(id, ct).ConfigureAwait(false);
        if (game is null)
            return NotFound(id);
        var metadata = game.MetadataOrEmpty;
        var settings = LibraryMetadataSettings.From(options);
        IReadOnlyList<ILibraryMetadataProvider> chain;
        IReadOnlyList<string> providers;
        try
        {
            chain = MetadataProviders();
            providers = LibraryMetadataChain.ResolveProviders(game, input.Provider, settings, chain);
        }
        catch (LibraryExtensionException exception)
        {
            return ProductCommandResult.Refusal(exception.Code, exception.Message);
        }

        if (!input.Yes)
        {
            var previewFields = new List<ResultField>
            {
                new("Provider", string.Join(", ", providers)),
                new("Source", metadata.Source ?? "—"),
                new("SourceId", metadata.SourceId ?? "—"),
                new("Consent",
                    "Re-run with --yes to fetch metadata and artwork from the provider chain."),
                new("Next", $"rl library metadata fetch {LibraryText.Quote(id)} --yes"),
            };
            return new RichProductResult(
                true,
                previewFields,
                new PresentationView(
                [
                    new FieldsSection(
                        previewFields.Select(field => PresentedField.Of(field.Label, field.Value))
                            .ToArray())
                    {
                        Title = "Metadata preview",
                    },
                ]),
                new LibraryMetadataResult(
                    id, string.Join(", ", providers), true, false, [], [], "Nothing was fetched."));
        }

        OnlineMetadataPatch patch;
        try
        {
            var fetched = await LibraryMetadataChain.FetchAsync(
                game, input.Provider, settings, chain, http, ct).ConfigureAwait(false);
            patch = fetched.Patch;
            providers = fetched.Providers;
        }
        catch (LibraryExtensionException exception)
        {
            return ProductCommandResult.Refusal(exception.Code, exception.Message);
        }

        var artworkEntries = new List<LibraryArtworkEntry>();
        foreach (var (role, url) in patch.ArtworkUrls)
        {
            try
            {
                var path = await artworkCache.DownloadAsync(game.Id, role, url, ct)
                    .ConfigureAwait(false);
                artworkEntries.Add(new LibraryArtworkEntry(
                    id, role, url, path, "cached", null));
            }
            catch (LibraryArtworkException exception)
            {
                artworkEntries.Add(new LibraryArtworkEntry(
                    id, role, url, null, "failed", exception.Message));
            }
        }

        var saved = await repository.UpdateMetadataAsync(
            id,
            new LibraryMetadataPatch(
                Year: patch.Metadata.Year,
                Developer: patch.Metadata.Developer,
                Publisher: patch.Metadata.Publisher,
                Platform: patch.Metadata.Platform,
                Description: patch.Metadata.Description,
                Genres: patch.Metadata.Genres,
                Artwork: ArtworkPatch(artworkEntries)),
            ct).ConfigureAwait(false);
        if (saved is null)
            return NotFound(id);
        var result = new LibraryMetadataResult(
            id,
            string.Join(", ", providers),
            false,
            true,
            patch.Fields,
            artworkEntries,
            patch.Fields.Count == 0 && artworkEntries.Count == 0
                ? "The provider chain returned no additional metadata."
                : null);
        var rows = artworkEntries
            .Select(entry => new[]
            {
                ProductPresentation.Cell(entry.Role),
                ProductPresentation.Cell(
                    entry.Status,
                    entry.Status == "cached" ? Emphasis.Positive : Emphasis.Warning),
                ProductPresentation.Cell(entry.CachedPath ?? entry.Source ?? "—", Emphasis.Muted),
            })
            .ToArray();
        var fields = new List<ResultField>
        {
            new("Provider", string.Join(", ", providers)),
            new("Updated", "yes"),
            new("Fields", string.Join(", ", patch.Fields)),
            new("Artwork", artworkEntries.Count(entry => entry.Status == "cached")
                .ToString(CultureInfo.InvariantCulture)),
            new("Next", $"rl library status {LibraryText.Quote(id)}"),
        };
        if (result.Detail is not null)
            fields.Add(new ResultField("Detail", result.Detail));
        return new RichProductResult(
            true,
            fields,
            new PresentationView(
            [
                new FieldsSection(
                    fields.Select(field => PresentedField.Of(field.Label, field.Value))
                        .ToArray())
                {
                    Title = "Online metadata",
                },
                new TableSection(["Role", "Status", "Path"], rows)
                {
                    Title = "Artwork",
                },
            ]),
            result);
    }

    private IReadOnlyList<ILibraryMetadataProvider> MetadataProviders()
    {
        if (providerSlot is null)
            return LibraryMetadataBuiltIns.Create();
        var contributions = providerSlot.Contributions;
        var verdicts = providerSlot.Verdicts;
        if (contributions.Count == 0 && verdicts.Count == 0)
            return LibraryMetadataBuiltIns.Create();
        // A denied or misconfigured third-party candidate must not hide the honored built-ins.
        // The per-contribution verdicts are diagnostics; the chain runs every honored provider.
        if (contributions.Count == 0)
        {
            throw new LibraryMetadataException(
                LocalGameErrors.MetadataUnavailable, ProviderRefusal(providerSlot.Status));
        }
        return contributions.Select(contribution => contribution.Value).ToArray();
    }

    private static string ProviderRefusal(ExtensionPointStatus status) => status switch
    {
        ExtensionPointStatus.Conflicted =>
            "The library/metadata@1 provider point is conflicted; no metadata was fetched.",
        ExtensionPointStatus.DeniedByTrust =>
            "A metadata provider is below the point's trust minimum; no metadata was fetched.",
        ExtensionPointStatus.Misconfigured =>
            "The library/metadata@1 provider point is misconfigured; no metadata was fetched.",
        _ => "The library/metadata@1 provider point is unavailable.",
    };

    private static LibraryArtworkPatch ArtworkPatch(IReadOnlyList<LibraryArtworkEntry> entries)
    {
        var paths = entries
            .Where(entry => entry.CachedPath is not null
                && entry.Status is "cached" or "reused")
            .GroupBy(entry => entry.Role, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => group.Last().CachedPath!,
                StringComparer.Ordinal);
        return new LibraryArtworkPatch(
            Logo: paths.GetValueOrDefault("logo"),
            Cover: paths.GetValueOrDefault("cover"),
            Banner: paths.GetValueOrDefault("banner"),
            Hero: paths.GetValueOrDefault("hero"),
            Icon: paths.GetValueOrDefault("icon"));
    }
}

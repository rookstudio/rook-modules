using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Re.Abi;
using Re.Application;
using Re.Application.Operations;
using Re.Module.Sdk;
using Re.Product;
using Re.Vocab.Core;

namespace Re.Module.Library.Local;

internal sealed partial class LibraryOperations
{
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
                var (updated, cacheEntries) = artworkCache.Cache(game);
                entries.AddRange(cacheEntries);
                cached += cacheEntries.Count(entry => entry.Status is "cached" or "reused");
                skipped += cacheEntries.Count(entry => entry.Status == "missing");
                if (cacheEntries.Any(entry => entry.Status is "cached" or "reused"))
                    await repository.SaveAsync(updated, ct).ConfigureAwait(false);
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
        IReadOnlyList<string> providers;
        try
        {
            providers = LibraryMetadataChain.ResolveProviders(game, input.Provider, settings);
        }
        catch (LibraryMetadataException exception)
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
            var chain = await LibraryMetadataChain.FetchAsync(
                game, input.Provider, settings, http, ct).ConfigureAwait(false);
            patch = chain.Patch;
            providers = chain.Providers;
        }
        catch (LibraryMetadataException exception)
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

        var saved = await repository.UpdateAsync(
            id,
            current =>
            {
                var currentMetadata = current.MetadataOrEmpty;
                var currentArtwork = current.ArtworkOrEmpty;
                foreach (var entry in artworkEntries.Where(entry => entry.Status == "cached"))
                {
                    if (entry.CachedPath is not null)
                        currentArtwork = LibraryArtworkCache.WithRole(
                            currentArtwork, entry.Role, entry.CachedPath);
                }

                return current with
                {
                    Metadata = currentMetadata with
                    {
                        Year = currentMetadata.Year ?? patch.Metadata.Year,
                        Developer = currentMetadata.Developer ?? patch.Metadata.Developer,
                        Publisher = currentMetadata.Publisher ?? patch.Metadata.Publisher,
                        Platform = currentMetadata.Platform ?? patch.Metadata.Platform,
                        Description = currentMetadata.Description ?? patch.Metadata.Description,
                        Genres = currentMetadata.Genres ?? patch.Metadata.Genres,
                    },
                    Artwork = currentArtwork,
                };
            },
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

    private static IReadOnlyList<LibraryImportCandidate> ReadRookExport(string file)
    {
        var path = Path.GetFullPath(LibraryText.ExpandPath(file));
        if (!File.Exists(path))
        {
            throw new LibraryImportException(
                LocalGameErrors.ImportSourceMissing,
                $"Rook library export not found at {path}.");
        }

        try
        {
            var document = JsonSerializer.Deserialize<LibraryExport>(
                File.ReadAllText(path), ExportJson);
            if (document is null || document.SchemaVersion != ExportSchemaVersion)
            {
                throw new LibraryImportException(
                    LocalGameErrors.ExportInvalid,
                    $"'{path}' is not a schema-{ExportSchemaVersion} Rook library export.");
            }

            return document.Games
                .Select(game => new LibraryImportCandidate(game, "Rook library export"))
                .ToArray();
        }
        catch (LibraryImportException)
        {
            throw;
        }
        catch (Exception exception) when (exception is
            IOException or UnauthorizedAccessException or JsonException)
        {
            throw new LibraryImportException(
                LocalGameErrors.ExportInvalid,
                $"Could not read '{path}': {exception.Message}");
        }
    }

    private static bool IsImportable(LocalGame game) =>
        IsValidId(game.Id)
        && !string.IsNullOrWhiteSpace(game.Name)
        && game.DefaultProfile is { } profile
        && IsValidId(profile.Id)
        && IsOwnedProfile(profile);

    /// <summary>An imported recipe may name only absolute, existing, non-link files and directories
    /// it will launch or enter. A relative path, a traversing segment, a reparse point or a missing
    /// target is refused at import rather than trusted until launch time.</summary>
    private static bool IsOwnedProfile(LocalLaunchProfile profile)
    {
        if (!IsOwnedFile(profile.Executable))
            return false;
        if (!string.IsNullOrWhiteSpace(profile.WorkingDirectory)
            && !IsOwnedDirectory(profile.WorkingDirectory))
            return false;
        if (!string.IsNullOrWhiteSpace(profile.Prefix)
            && (!IsAbsoluteSafe(profile.Prefix)
                || (Directory.Exists(profile.Prefix) && IsLink(profile.Prefix))))
            return false;
        if (!string.IsNullOrWhiteSpace(profile.Runner)
            && !string.Equals(profile.Runner, LibraryRunner.Native, StringComparison.OrdinalIgnoreCase)
            && (Path.IsPathRooted(profile.Runner)
                || profile.Runner.Contains('/')
                || profile.Runner.Contains('\\'))
            && !IsOwnedFile(profile.Runner))
        {
            return false;
        }
        foreach (var (key, value) in profile.EnvironmentOrEmpty)
        {
            if (string.IsNullOrWhiteSpace(key)
                || key.Contains('=', StringComparison.Ordinal)
                || key.Contains('\0', StringComparison.Ordinal)
                || value.Contains('\0', StringComparison.Ordinal))
            {
                return false;
            }
        }
        return true;
    }

    private static bool IsOwnedFile(string path) =>
        IsAbsoluteSafe(path) && File.Exists(path) && !IsLink(path);

    private static bool IsOwnedDirectory(string path) =>
        IsAbsoluteSafe(path) && Directory.Exists(path) && !IsLink(path);

    private static bool IsAbsoluteSafe(string path)
    {
        if (string.IsNullOrWhiteSpace(path)
            || path.Contains('\0', StringComparison.Ordinal)
            || !Path.IsPathRooted(path))
        {
            return false;
        }
        try
        {
            _ = Path.GetFullPath(path);
        }
        catch (Exception exception) when (exception is ArgumentException
            or NotSupportedException
            or PathTooLongException)
        {
            return false;
        }
        return !path.Replace('\\', '/')
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Any(segment => segment is "." or "..");
    }

    private static bool IsLink(string path) =>
        (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0
        || new FileInfo(path).LinkTarget is not null
        || new DirectoryInfo(path).LinkTarget is not null;

    private static string ImportDetail(LocalGame game, string? detail)
    {
        var profile = game.DefaultProfile;
        var command = profile is null ? null : LibraryRunner.Build(profile, []).Display;
        return command is null
            ? detail ?? "—"
            : $"{detail ?? "—"}; command: {command}";
    }

    private static bool IsWineArch(string? value) =>
        value is "win32" or "win64";

    private static IReadOnlyDictionary<string, string>? OverridesOrNull(string? value)
    {
        var overrides = LibraryText.EnvironmentAssignments(value);
        return overrides.Count == 0 ? null : overrides;
    }

    private static bool IsValidId(string value)
    {
        if (value.Length is 0 or > 64 || !char.IsAsciiLetterOrDigit(value[0]))
            return false;
        return value.All(character =>
            char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-');
    }

    private static string NormalizeRunner(string? runner) =>
        string.IsNullOrWhiteSpace(runner)
            || runner.Trim().Equals(LibraryRunner.Native, StringComparison.OrdinalIgnoreCase)
                ? LibraryRunner.Native
                : LibraryText.NormalizeProgram(runner.Trim());

    private static string? Optional(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? Text(string? value, string? fallback) =>
        value is null ? fallback : Optional(value);

    private static string? PathText(string? value, string? fallback) =>
        value is null ? fallback : PathOrNull(value);

    private static string? PathOrNull(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? null
            : Path.GetFullPath(LibraryText.ExpandPath(value));

    private static string? DirectoryPath(string? value) => PathOrNull(value);

    private static IReadOnlyList<string>? ListOrNull(string? value)
    {
        var values = LibraryText.List(value);
        return values.Count == 0 ? null : values;
    }

    private static bool Contains(IReadOnlyList<string>? values, string needle) =>
        values is not null
        && values.Any(value => value.Equals(needle.Trim(), StringComparison.OrdinalIgnoreCase));

    private static bool EqualsText(string? value, string needle) =>
        string.Equals(value?.Trim(), needle.Trim(), StringComparison.OrdinalIgnoreCase);

    private static PresentationView ProductPanel(
        string title,
        IReadOnlyList<ResultField> fields) =>
        ProductPresentation.Panel(title, fields);

}

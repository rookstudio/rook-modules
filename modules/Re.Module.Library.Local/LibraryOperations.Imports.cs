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
    private async Task<ProductCommandResult> ExportAsync(
        LibraryExportInput input,
        CancellationToken ct)
    {
        var path = Path.GetFullPath(LibraryText.ExpandPath(input.Output));
        if (File.Exists(path) && !input.Yes)
        {
            return ProductCommandResult.Refusal(
                LocalGameErrors.ExportConfirmation,
                $"'{path}' already exists. Re-run with --yes to overwrite it.");
        }

        var games = await repository.ListAsync(ct).ConfigureAwait(false);
        var document = new LibraryExport(ExportSchemaVersion, games);
        var directory = Path.GetDirectoryName(path);
        try
        {
            if (!string.IsNullOrWhiteSpace(directory))
                Directory.CreateDirectory(directory);
            var temporary = path + ".tmp-" + Guid.NewGuid().ToString("n");
            try
            {
                await File.WriteAllTextAsync(
                    temporary,
                    JsonSerializer.Serialize(document, ExportJson),
                    ct).ConfigureAwait(false);
                File.Move(temporary, path, overwrite: input.Yes);
            }
            finally
            {
                if (File.Exists(temporary))
                    File.Delete(temporary);
            }
        }
        catch (Exception exception) when (exception is
            IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return ProductCommandResult.Failure($"Could not write '{path}': {exception.Message}");
        }

        var fields = new List<ResultField>
        {
            new("Action", "export"),
            new("Games", games.Count.ToString(CultureInfo.InvariantCulture)),
            new("File", path),
            new("Next", $"rl library import --from rook --file {LibraryText.Quote(path)} --yes"),
        };
        return new RichProductResult(
            true, fields, ProductPresentation.Panel("Local library exported", fields), document);
    }

    private async Task<ProductCommandResult> ImportAsync(
        LibraryImportInput input,
        CancellationToken ct)
    {
        var source = input.From.Trim().ToLowerInvariant();
        if (!LibraryImportSources.IsKnown(source))
        {
            return ProductCommandResult.Refusal(
                LocalGameErrors.ImportSourceInvalid,
                "Use --from " + LibraryImportSources.List().Replace(", rook", " or rook") + ".");
        }

        IReadOnlyList<LibraryImportCandidate> candidates;
        string? detail = null;
        try
        {
            if (source == RookSource)
            {
                if (string.IsNullOrWhiteSpace(input.File))
                {
                    return ProductCommandResult.Refusal(
                        LocalGameErrors.ImportSourceMissing,
                        "--from rook needs --file with a document written by 'rl library export'.");
                }

                candidates = ReadRookExport(input.File);
            }
            else
            {
                candidates = LibraryImportSources.Discover(source, options);
            }
        }
        catch (LibraryImportException exception)
        {
            return ProductCommandResult.Refusal(exception.Code, exception.Message);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return ProductCommandResult.Refusal(
                LocalGameErrors.ImportFailed, exception.Message);
        }

        var existing = (await repository.ListAsync(ct).ConfigureAwait(false))
            .Select(game => game.Id)
            .ToHashSet(StringComparer.Ordinal);
        var entries = new List<LibraryImportEntry>(candidates.Count);
        var imported = 0;
        var skipped = 0;
        foreach (var candidate in candidates)
        {
            var game = candidate.Game;
            if (!IsImportable(game))
            {
                skipped++;
                entries.Add(new LibraryImportEntry(
                    game.Id, game.Name, source, "skipped",
                    candidate.Detail ?? "The recipe is missing a valid id, name or launch profile."));
                continue;
            }

            if (!existing.Add(game.Id))
            {
                skipped++;
                entries.Add(new LibraryImportEntry(
                    game.Id, game.Name, source, "skipped",
                    "An entry with this id already exists; import never overwrites."));
                continue;
            }

            if (!input.Yes)
            {
                entries.Add(new LibraryImportEntry(
                    game.Id, game.Name, source, "preview",
                    ImportDetail(game, candidate.Detail)));
                continue;
            }

            try
            {
                if (!await repository.TryAddAsync(game, ct).ConfigureAwait(false))
                {
                    skipped++;
                    entries.Add(new LibraryImportEntry(
                        game.Id, game.Name, source, "skipped",
                        "An entry with this id already exists; import never overwrites."));
                    continue;
                }

                imported++;
                entries.Add(new LibraryImportEntry(
                    game.Id, game.Name, source, "imported",
                    ImportDetail(game, candidate.Detail)));
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                skipped++;
                entries.Add(new LibraryImportEntry(
                    game.Id, game.Name, source, "failed", exception.Message));
            }
        }

        var rows = entries
            .Select(entry => new[]
            {
                ProductPresentation.Cell(entry.Id, Emphasis.Muted),
                ProductPresentation.Cell(entry.Name),
                ProductPresentation.Cell(
                    entry.Status,
                    entry.Status is "failed" or "skipped"
                        ? Emphasis.Warning
                        : entry.Status == "imported"
                            ? Emphasis.Positive
                            : Emphasis.Muted),
                ProductPresentation.Cell(entry.Detail ?? "—", Emphasis.Muted),
            })
            .ToArray();
        var table = new TableSection(
            ["Id", "Game", "Status", "Detail"], rows)
        {
            Title = input.Yes ? "Imported local games" : "Import preview",
        };
        var fields = new List<ResultField>
        {
            new("Source", source),
            new("Found", candidates.Count.ToString(CultureInfo.InvariantCulture)),
        };
        if (input.Yes)
        {
            fields.Add(new ResultField("Imported", imported.ToString(CultureInfo.InvariantCulture)));
            fields.Add(new ResultField("Skipped", skipped.ToString(CultureInfo.InvariantCulture)));
            fields.Add(new ResultField("Next", "rl library list"));
        }
        else
        {
            var ready = entries.Count(entry => entry.Status == "preview");
            fields.Add(new ResultField("Ready", ready.ToString(CultureInfo.InvariantCulture)));
            fields.Add(new ResultField("Skipped", skipped.ToString(CultureInfo.InvariantCulture)));
            fields.Add(new ResultField(
                "Consent", "Re-run with --yes to write these recipes. The source is not modified."));
            fields.Add(new ResultField("Next", source == RookSource
                ? $"rl library import --from rook --file {LibraryText.Quote(input.File!)} --yes"
                : $"rl library import --from {source} --yes"));
        }

        detail ??= source == SteamShortcutImport.Source && candidates.Count == 0
            ? "No non-Steam shortcuts were found. Use --from steam-apps for installed Steam apps."
            : source == SteamAppImport.Source && candidates.Count == 0
                ? "Steam has no installed apps to import."
                : source == HeroicImport.Source && candidates.Count == 0
                    ? "Heroic has no installed games in its store caches."
                    : source == GogImport.Source && candidates.Count == 0
                        ? "No installed GOG manifests were found."
                        : source == BottlesImport.Source && candidates.Count == 0
                            ? "No Bottles external programs were found."
                            : source == RetroArchImport.Source && candidates.Count == 0
                                ? "No RetroArch playlists were found."
                                : source == RookSource && candidates.Count == 0
                                    ? "The export contains no games."
                                    : null;
        if (detail is not null)
            fields.Add(new ResultField("Detail", detail));
        return new RichProductResult(
            true,
            fields,
            new PresentationView(
            [
                new FieldsSection(
                    fields.Select(field => PresentedField.Of(field.Label, field.Value))
                        .ToArray())
                {
                    Title = "Import",
                },
                table,
            ]),
            new LibraryImportResult(source, candidates.Count, imported, skipped, entries, detail));
    }


}

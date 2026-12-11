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

        var overlays = await overlay.ListAsync(ct).ConfigureAwait(false);
        var games = (await repository.ListAsync(ct).ConfigureAwait(false))
            .Select(game => ApplyOverlay(
                game,
                overlays.TryGetValue(OverlayId(game.Id), out var user) ? user : null))
            .ToArray();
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
            new("Games", games.Length.ToString(CultureInfo.InvariantCulture)),
            new("File", path),
            new("Next", $"rl library import --from rook --file {LibraryText.Quote(path)} --yes"),
        };
        return new RichProductResult(
            true, fields, ProductPresentation.Panel("Local library exported", fields), document);
    }
}

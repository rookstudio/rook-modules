using System.Globalization;
using Re.Abi;
using Re.Application;
using Re.Application.Operations;
using Re.Module.Sdk;
using Re.Product;
using Re.Vocab.Core;

namespace Re.Module.Library.Import;

/// <summary>The read-only import surface for recipes from other launchers.</summary>
public interface IImportOperations : IProductOperations;

/// <summary>Discovers and writes local recipes from Lutris, Steam shortcuts/apps, Heroic, GOG,
/// Bottles, RetroArch or a Rook export. Discovery never runs another launcher and import never
/// overwrites an existing id.</summary>
internal sealed class ImportOperations(
    ILibraryRecipeAuthority repository,
    ModuleOptions options,
    ExtensionPointSlot<ILibraryImportSource> sources) : IImportOperations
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
                ("library.import", LibraryImportInput value) => await ImportAsync(value, ct)
                    .ConfigureAwait(false),
                _ => ProductCommandResult.Failure(
                    $"Import operation '{operation}' is not available in this build."),
            };
        }
        catch (LibraryImportException exception)
        {
            return ProductCommandResult.Refusal(exception.Code, exception.Message);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return ProductCommandResult.Failure(exception.Message);
        }
    }
    private async Task<ProductCommandResult> ImportAsync(
        LibraryImportInput input,
        CancellationToken ct)
    {
        var source = input.From.Trim().ToLowerInvariant();
        var provider = ResolveSource(source);
        if (provider is null)
        {
            return ProductCommandResult.Refusal(
                LocalGameErrors.ImportSourceInvalid,
                "Use --from " + AvailableSources() + ".");
        }

        if (!provider.IsSupportedOnCurrentHost)
        {
            return ProductCommandResult.Refusal(
                LocalGameErrors.ImportSourceMissing,
                $"--from {source} reads a Linux launcher and is only available on Linux. "
                + "Use --from steam, steam-apps, gog or rook on this host.");
        }

        IReadOnlyList<LibraryImportCandidate> candidates;
        string? detail = null;
        try
        {
            candidates = provider.Discover(new LibraryImportRequest(source, options, input.File));
        }
        catch (LibraryExtensionException exception)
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
                var added = await repository.AddAsync(game, ct).ConfigureAwait(false);
                if (!added.Added)
                {
                    skipped++;
                    entries.Add(new LibraryImportEntry(
                        game.Id, game.Name, source, "skipped",
                        added.Message is null
                            ? "An entry with this id already exists; import never overwrites."
                            : $"{added.Code}: {added.Message}"));
                    continue;
                }

                imported++;
                entries.Add(new LibraryImportEntry(
                    game.Id, game.Name, source, "imported",
                    ImportDetail(added.Game ?? game, candidate.Detail)));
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
            fields.Add(new ResultField("Next", string.IsNullOrWhiteSpace(input.File)
                ? $"rl library import --from {source} --yes"
                : $"rl library import --from {source} --file {LibraryText.Quote(input.File!)} --yes"));
        }

        if (detail is null && candidates.Count == 0)
            detail = provider.EmptyResultDetail;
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

    /// <summary>The requested source from the live point. Direct construction without a bound
    /// point falls back to the built-in scanners so the operations stay usable on their own.</summary>
    private ILibraryImportSource? ResolveSource(string source)
    {
        foreach (var contribution in sources.Contributions)
        {
            if (string.Equals(contribution.Value.Id, source, StringComparison.Ordinal))
                return contribution.Value;
        }

        if (sources.Contributions.Count == 0 && sources.Verdicts.Count == 0)
            return LibraryImportSources.Find(source);
        return null;
    }

    private string AvailableSources()
    {
        var ids = sources.Contributions
            .Select(contribution => contribution.Value.Id)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (ids.Count == 0)
            ids = LibraryImportSources.Names.ToList();
        if (ids.Count <= 1)
            return ids.Count == 0 ? "(none)" : ids[0];
        return string.Join(", ", ids.Take(ids.Count - 1)) + " or " + ids[^1];
    }

    private static bool IsImportable(LocalGame game) =>
        LibraryText.IsValidId(game.Id)
        && !string.IsNullOrWhiteSpace(game.Name)
        && game.DefaultProfile is { } profile
        && LibraryText.IsValidId(profile.Id)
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

}

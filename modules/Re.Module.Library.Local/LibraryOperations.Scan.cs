using System.Globalization;
using Re.GameKit;
using Re.Product;
using Re.Vocab.Core;

namespace Re.Module.Library.Local;

internal sealed partial class LibraryOperations
{
    private async Task<ProductCommandResult> ScanAsync(
        LibraryScanInput input,
        CancellationToken ct)
    {
        var requested = string.IsNullOrWhiteSpace(input.From)
            ? "auto"
            : input.From.Trim().ToLowerInvariant();
        var source = requested switch
        {
            "desktop" => "desktop",
            "executables" => "executables",
            "start-menu" or "shortcuts" or "lnk" => "start-menu",
            "applications" or "apps" => "applications",
            "auto" when OperatingSystem.IsWindows() => "start-menu",
            "auto" when OperatingSystem.IsMacOS() => "applications",
            "auto" => "desktop",
            _ => "",
        };
        if (source.Length == 0)
        {
            return ProductCommandResult.Refusal(
                LocalGameErrors.Invalid,
                "Use --from auto, desktop, start-menu, applications or executables.");
        }

        if ((source is "executables" or "start-menu" or "applications")
            && input.Depth is < 1 or > 8)
        {
            return ProductCommandResult.Refusal(
                LocalGameErrors.Invalid, "--depth must be between 1 and 8.");
        }

        var explicitRoot = !string.IsNullOrWhiteSpace(input.Root);
        IReadOnlyList<string> directories;
        ScannedGameDiscovery discovery;
        try
        {
            if (source == "executables")
            {
                if (!explicitRoot)
                {
                    return ProductCommandResult.Refusal(
                        LocalGameErrors.Invalid,
                        "Executable scanning needs an explicit --root directory; it never walks "
                        + "the whole disk or a launcher's tree. Use 'rl library add' for one game.");
                }

                directories = LibraryScanPaths.ExecutableDirectories(input.Root);
                discovery = ExecutableScan.Discover(directories, input.Depth);
            }
            else if (source == "start-menu")
            {
                if (!explicitRoot && !OperatingSystem.IsWindows())
                {
                    return ProductCommandResult.Refusal(
                        LocalGameErrors.Invalid,
                        "Start Menu scanning is automatic only on Windows. Pass --root with a "
                        + "folder of .lnk shortcuts or use --from executables.");
                }

                directories = explicitRoot
                    ? LibraryScanPaths.ExecutableDirectories(input.Root)
                    : LibraryScanPaths.StartMenuDirectories();
                discovery = WindowsShortcutScan.Discover(
                    directories, input.Depth, requireGameTarget: !explicitRoot);
            }
            else if (source == "applications")
            {
                if (!explicitRoot && !OperatingSystem.IsMacOS())
                {
                    return ProductCommandResult.Refusal(
                        LocalGameErrors.Invalid,
                        "Application scanning is automatic only on macOS. Pass --root with an "
                        + "Applications folder or use --from executables.");
                }

                directories = explicitRoot
                    ? LibraryScanPaths.ExecutableDirectories(input.Root)
                    : LibraryScanPaths.MacApplicationDirectories();
                discovery = ExecutableScan.Discover(
                    directories,
                    input.Depth,
                    bundlesOnly: true,
                    requireGameCategory: !explicitRoot);
            }
            else
            {
                directories = LibraryScanPaths.DesktopDirectories(input.Root);
                discovery = DesktopEntryScan.Discover(directories);
            }
        }
        catch (Exception exception) when (exception is
            ArgumentException or NotSupportedException or PathTooLongException)
        {
            return ProductCommandResult.Refusal(LocalGameErrors.Invalid, exception.Message);
        }

        var existingGames = await repository.ListAsync(ct).ConfigureAwait(false);
        var existing = existingGames
            .Select(game => game.Id)
            .ToHashSet(StringComparer.Ordinal);
        var scannedIds = new Dictionary<string, string>(StringComparer.Ordinal);
        var owners = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var game in existingGames)
        {
            var metadata = game.MetadataOrEmpty;
            if (!string.IsNullOrWhiteSpace(metadata.Source)
                && !string.IsNullOrWhiteSpace(metadata.SourceId))
            {
                scannedIds.TryAdd(
                    metadata.Source + "\0" + metadata.SourceId, game.Id);
                owners.TryAdd(game.Id, metadata.SourceId);
            }
        }

        var reserved = new HashSet<string>(existing, StringComparer.Ordinal);
        var entries = new List<LibraryScanEntry>(discovery.Entries.Count);
        var ignored = discovery.Shadowed;
        var ready = 0;
        var imported = 0;
        var skipped = 0;
        foreach (var scanned in discovery.Entries)
        {
            var read = scanned.Read;
            if (!read.IsGameEntry)
            {
                ignored++;
                continue;
            }

            if (read.Candidate is null)
            {
                skipped++;
                entries.Add(new LibraryScanEntry(
                    read.BaseId,
                    read.Name ?? read.BaseId,
                    null,
                    scanned.File,
                    "skipped",
                    read.Reason ?? "The source entry could not be parsed safely."));
                continue;
            }

            var candidate = read.Candidate;
            if (scannedIds.TryGetValue(
                    candidate.Source + "\0" + candidate.SourceId, out var existingId))
            {
                skipped++;
                entries.Add(new LibraryScanEntry(
                    existingId,
                    candidate.Name,
                    candidate.Executable,
                    candidate.File,
                    "skipped",
                    "This source entry is already in the library; scan never overwrites."));
                continue;
            }

            var id = Reserve(candidate.BaseId, existing, owners, reserved);
            if (id is null)
            {
                skipped++;
                entries.Add(new LibraryScanEntry(
                    candidate.BaseId,
                    candidate.Name,
                    candidate.Executable,
                    candidate.File,
                    "skipped",
                    "An entry with this id already exists; scan never overwrites."));
                continue;
            }

            if (!input.Yes)
            {
                ready++;
                entries.Add(new LibraryScanEntry(
                    id,
                    candidate.Name,
                    candidate.Executable,
                    candidate.File,
                    "ready",
                    null));
                continue;
            }

            try
            {
                var added = await repository.AddAsync(GameFrom(candidate, id), ct)
                    .ConfigureAwait(false);
                if (!added.Added)
                {
                    skipped++;
                    entries.Add(new LibraryScanEntry(
                        id,
                        candidate.Name,
                        candidate.Executable,
                        candidate.File,
                        "skipped",
                        added.Message
                            ?? "An entry with this id already exists; scan never overwrites."));
                    continue;
                }

                imported++;
                entries.Add(new LibraryScanEntry(
                    id,
                    candidate.Name,
                    candidate.Executable,
                    candidate.File,
                    "imported",
                    null));
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                skipped++;
                entries.Add(new LibraryScanEntry(
                    id,
                    candidate.Name,
                    candidate.Executable,
                    candidate.File,
                    "skipped",
                    exception.Message));
            }
        }

        string? detail = directories.Count == 0
            ? "No scan directories were found."
            : discovery.Scanned == 0
                ? source switch
                {
                    "desktop" => "No .desktop files were found in the scanned directories.",
                    "start-menu" => "No .lnk shortcuts were found in the scanned directories.",
                    "applications" => "No .app bundles were found in the scanned directories.",
                    _ => "No executable or .app bundle was found in the scanned roots.",
                }
                : !input.Yes && ready == 0
                    ? "No new game entries were found."
                    : input.Yes && imported == 0
                        ? "No new games were added."
                        : null;

        var rows = entries.Select(entry => new[]
        {
            ProductPresentation.Cell(entry.Id, Emphasis.Muted),
            ProductPresentation.Cell(entry.Name),
            ProductPresentation.Cell(
                entry.Executable is null ? "—" : DisplayText.Home(entry.Executable),
                Emphasis.Info),
            ProductPresentation.Cell(DisplayText.Home(entry.SourceFile), Emphasis.Muted),
            ProductPresentation.Cell(
                entry.Status,
                entry.Status == "skipped"
                    ? Emphasis.Warning
                    : entry.Status == "imported"
                        ? Emphasis.Positive
                        : Emphasis.Muted),
            ProductPresentation.Cell(entry.Reason ?? "—", Emphasis.Muted),
        }).ToArray();
        var table = new TableSection(
            ["Id", "Game", "Executable", "Source file", "Status", "Detail"], rows)
        {
            Title = input.Yes ? "Scanned local games" : "Scan preview",
        };

        var rootArgument = string.IsNullOrWhiteSpace(input.Root)
            ? string.Empty
            : $" --root {LibraryText.Quote(input.Root)}";
        var fields = new List<ResultField>
        {
            new("Source", source),
            new("Mode", input.Yes ? "apply" : "preview"),
            new("Directories", directories.Count.ToString(CultureInfo.InvariantCulture)),
            new("Scanned", discovery.Scanned.ToString(CultureInfo.InvariantCulture)),
            new("Ignored", ignored.ToString(CultureInfo.InvariantCulture)),
        };
        if (input.Yes)
        {
            fields.Add(new ResultField(
                "Imported", imported.ToString(CultureInfo.InvariantCulture)));
            fields.Add(new ResultField(
                "Skipped", skipped.ToString(CultureInfo.InvariantCulture)));
            fields.Add(new ResultField("Next", "rl library list"));
        }
        else
        {
            fields.Add(new ResultField("Ready", ready.ToString(CultureInfo.InvariantCulture)));
            fields.Add(new ResultField(
                "Skipped", skipped.ToString(CultureInfo.InvariantCulture)));
            fields.Add(new ResultField(
                "Consent", "Re-run with --yes to add these games. Scanning changes nothing."));
            fields.Add(new ResultField(
                "Next",
                ready == 0
                    ? "rl library add"
                    : $"rl library scan --from {source}{rootArgument} --yes"));
        }

        if (detail is not null)
            fields.Add(new ResultField("Detail", detail));

        var payload = new LibraryScanResult(
            source,
            input.Yes,
            directories.Count,
            discovery.Scanned,
            ignored,
            ready,
            imported,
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
                    Title = "Library scan",
                },
                table,
            ]),
            payload);
    }

    /// <summary>Returns the first free id for a candidate. A bare slug owned by an entry the
    /// scanner did not create is a stable-id duplicate and is skipped; a slug shared with another
    /// desktop entry (in the library or this run) gets a deterministic numeric suffix. A new id
    /// never overwrites an existing one, so the suffix skips every occupied address.</summary>
    private static string? Reserve(
        string baseId,
        HashSet<string> existing,
        IReadOnlyDictionary<string, string> owners,
        HashSet<string> reserved)
    {
        if (!existing.Contains(baseId) && reserved.Add(baseId))
            return baseId;
        if (existing.Contains(baseId) && !owners.ContainsKey(baseId))
            return null;
        for (var number = 2; ; number++)
        {
            var candidate = LibraryScanIds.Suffixed(baseId, number);
            if (!existing.Contains(candidate) && reserved.Add(candidate))
                return candidate;
        }
    }

    private static LocalGame GameFrom(ScannedGameCandidate candidate, string id) =>
        new(
            id,
            candidate.Name,
            Metadata: new LocalGameMetadata(
                Platform: PlatformFor(candidate),
                Source: candidate.Source,
                SourceId: candidate.SourceId),
            Artwork: candidate.Icon is null
                ? null
                : new LocalGameArtwork(Icon: candidate.Icon),
            Profiles:
            [
                new LocalLaunchProfile(
                    "default",
                    "Default",
                    candidate.Executable,
                    Runner: LibraryRunner.Native,
                    WorkingDirectory: candidate.WorkingDirectory,
                    Arguments: candidate.Arguments,
                    Environment: candidate.Environment,
                    IsDefault: true,
                    RunnerKind: LibraryRunnerKinds.Native),
            ],
            AddedAt: DateTimeOffset.UtcNow);

    private static string? PlatformFor(ScannedGameCandidate candidate) =>
        candidate.Source switch
        {
            "desktop" => "Linux",
            "start-menu" => "Windows",
            "macos-app" => "macOS",
            _ when Path.GetExtension(candidate.Executable)
                .Equals(".exe", StringComparison.OrdinalIgnoreCase) => "Windows",
            _ when OperatingSystem.IsWindows() => "Windows",
            _ when OperatingSystem.IsMacOS() => "macOS",
            _ => null,
        };
}

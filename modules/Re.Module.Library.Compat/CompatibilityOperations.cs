using System.Diagnostics;
using System.Globalization;
using Re.Abi;
using Re.Application;
using Re.Application.Operations;
using Re.Module.Sdk;
using Re.Product;
using Re.Vocab.Core;

namespace Re.Module.Library.Compat;

/// <summary>The compatibility surface exposed to the CLI and to the recipe module.</summary>
public interface ICompatibilityOperations : IProductOperations;

/// <summary>Managed runners, DXVK/VKD3D components and Wine prefix tools. The class also
/// implements the narrow <see cref="ICompatibilityRuntime"/> seam the recipe module imports.</summary>
internal sealed partial class CompatibilityOperations(
    LibraryRecipeStore repository,
    ManagedRunnerRepository managedRunners,
    ManagedComponentRepository managedComponents,
    ModuleOptions options)
    : ICompatibilityOperations, ICompatibilityRuntime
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
                ("library.runner.list", LibraryRunnerListInput) =>
                    await RunnerListAsync(ct).ConfigureAwait(false),
                ("library.runner.catalog", LibraryRunnerCatalogInput) =>
                    await RunnerCatalogAsync(ct).ConfigureAwait(false),
                ("library.runner.update", LibraryRunnerUpdateInput value) =>
                    await RunnerUpdateAsync(value, ct).ConfigureAwait(false),
                ("library.runner.install", LibraryRunnerInstallInput value) =>
                    await RunnerInstallAsync(value, ct).ConfigureAwait(false),
                ("library.runner.remove", LibraryRunnerRemoveInput value) =>
                    await RunnerRemoveAsync(value, ct).ConfigureAwait(false),
                ("library.prefix.init", LibraryPrefixInitInput value) =>
                    await PrefixInitAsync(value, ct).ConfigureAwait(false),
                ("library.prefix.winetricks", LibraryPrefixWinetricksInput value) =>
                    await PrefixWinetricksAsync(value, ct).ConfigureAwait(false),
                ("library.prefix.winecfg", LibraryPrefixWinecfgInput value) =>
                    await PrefixGuiToolAsync(
                        value.Id, value.Profile, "winecfg", null, value.Yes, ct)
                        .ConfigureAwait(false),
                ("library.prefix.regedit", LibraryPrefixRegeditInput value) =>
                    await PrefixGuiToolAsync(
                        value.Id, value.Profile, "regedit", value.File, value.Yes, ct)
                        .ConfigureAwait(false),
                ("library.component.list", LibraryComponentListInput) =>
                    await ComponentListAsync(ct).ConfigureAwait(false),
                ("library.component.install", LibraryComponentInstallInput value) =>
                    await ComponentInstallAsync(value, ct).ConfigureAwait(false),
                ("library.component.remove", LibraryComponentRemoveInput value) =>
                    await ComponentRemoveAsync(value, ct).ConfigureAwait(false),
                ("library.component.apply", LibraryComponentApplyInput value) =>
                    await ComponentApplyAsync(value, ct).ConfigureAwait(false),
                ("library.component.revert", LibraryComponentRevertInput value) =>
                    await ComponentRevertAsync(value, ct).ConfigureAwait(false),
                ("library.component.status", LibraryComponentStatusInput value) =>
                    await ComponentStatusAsync(value, ct).ConfigureAwait(false),
                _ => ProductCommandResult.Failure(
                    $"Compatibility operation '{operation}' is not available in this build."),
            };
        }
        catch (ComponentException exception)
        {
            return ProductCommandResult.Refusal(exception.Code, exception.Message);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return ProductCommandResult.Failure(exception.Message);
        }
    }

    public async Task<CompatibilityRunner?> FindRunnerAsync(
        string id,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(id))
            return null;
        var runner = await managedRunners.GetAsync(id.Trim(), ct).ConfigureAwait(false);
        return runner is null
            ? null
            : new CompatibilityRunner(
                runner.Id, runner.Kind, runner.Version, runner.Executable);
    }

    private static ProductCommandResult NotFound(string id) =>
        ProductCommandResult.Refusal(
            LocalGameErrors.NotFound, $"No local recipe has id '{id}'.");

    private static ProductCommandResult ProfileNotFound(string id) =>
        ProductCommandResult.Refusal(
            LocalGameErrors.ProfileNotFound,
            $"No launch profile has id '{id}'.");

    private static PresentationView ProductPanel(
        string title,
        IReadOnlyList<ResultField> fields) =>
        ProductPresentation.Panel(title, fields);
    private Task<ProductCommandResult> RunnerCatalogAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        RunnerCatalog catalog;
        try
        {
            catalog = RunnerCatalogLoader.Load(options);
        }
        catch (ManagedRunnerException exception)
        {
            return Task.FromResult(ProductCommandResult.Refusal(
                exception.Code, exception.Message));
        }

        var rows = catalog.Entries.Select(entry => new[]
        {
            ProductPresentation.Cell(entry.Id, Emphasis.Muted),
            ProductPresentation.Cell(entry.Kind, Emphasis.Info),
            ProductPresentation.Cell(entry.Version),
            ProductPresentation.Cell($"{entry.HashAlgorithm} {entry.Hash[..12]}…", Emphasis.Muted),
            ProductPresentation.Cell(entry.Bytes.ToString(CultureInfo.InvariantCulture), Emphasis.Muted),
        }).ToArray();
        var fields = new List<ResultField>
        {
            new("Offers", catalog.Entries.Count.ToString(CultureInfo.InvariantCulture)),
            new("Wine", catalog.Entries.Count(entry => entry.Kind == LibraryRunnerKinds.Wine)
                .ToString(CultureInfo.InvariantCulture)),
            new("Proton", catalog.Entries.Count(entry => entry.Kind == LibraryRunnerKinds.Proton)
                .ToString(CultureInfo.InvariantCulture)),
        };
        return Task.FromResult<ProductCommandResult>(new RichProductResult(
            true,
            fields,
            new PresentationView(
            [
                new FieldsSection(
                    fields.Select(field => PresentedField.Of(field.Label, field.Value))
                        .ToArray())
                {
                    Title = "Runner catalog",
                },
                new TableSection(
                    ["Id", "Kind", "Version", "Checksum", "Bytes"], rows)
                {
                    Title = "Pinned offers",
                },
            ]),
            catalog));
    }

    private async Task<ProductCommandResult> RunnerUpdateAsync(
        LibraryRunnerUpdateInput input,
        CancellationToken ct)
    {
        if (input.All == (input.Id is not null))
        {
            return ProductCommandResult.Refusal(
                ManagedRunnerErrors.Invalid, "Pass exactly one of --all or --id.");
        }

        RunnerCatalog catalog;
        try
        {
            catalog = RunnerCatalogLoader.Load(options);
        }
        catch (ManagedRunnerException exception)
        {
            return ProductCommandResult.Refusal(exception.Code, exception.Message);
        }

        var installed = await managedRunners.ListAsync(ct).ConfigureAwait(false);
        var selected = input.All
            ? installed
            : installed.Where(runner =>
                runner.Id.Equals(input.Id!.Trim(), StringComparison.Ordinal)).ToArray();
        if (!input.All && selected.Count == 0)
        {
            return ProductCommandResult.Refusal(
                ManagedRunnerErrors.NotFound, $"No managed runner has id '{input.Id}'.");
        }

        var entries = new List<RunnerUpdateEntry>();
        foreach (var runner in selected)
        {
            var offer = catalog.Entries.FirstOrDefault(entry =>
                entry.Id.Equals(runner.Id, StringComparison.Ordinal));
            if (offer is null)
            {
                entries.Add(new RunnerUpdateEntry(
                    runner.Id, runner.Version, null, "no-offer",
                    "The pinned catalog has no entry with this id."));
                continue;
            }

            if (offer.Version.Equals(runner.Version, StringComparison.Ordinal)
                && offer.HashAlgorithm.Equals(runner.HashAlgorithm, StringComparison.Ordinal)
                && offer.Hash.Equals(runner.Hash, StringComparison.Ordinal))
            {
                entries.Add(new RunnerUpdateEntry(
                    runner.Id, runner.Version, offer.Version, "up-to-date", null));
                continue;
            }

            if (input.Check || !input.Yes)
            {
                entries.Add(new RunnerUpdateEntry(
                    runner.Id, runner.Version, offer.Version, "available",
                    "Re-run with --yes to apply this update."));
                continue;
            }

            var (updated, error) = await InstallManagedAsync(
                offer.Id,
                offer.Kind,
                offer.Version,
                offer.Url,
                offer.Hash,
                offer.HashAlgorithm,
                replace: true,
                ct).ConfigureAwait(false);
            entries.Add(error is null && updated is not null
                ? new RunnerUpdateEntry(runner.Id, runner.Version, offer.Version, "updated", null)
                : new RunnerUpdateEntry(
                    runner.Id, runner.Version, offer.Version, "failed",
                    error is null
                        ? null
                        : error.Fields
                            .Where(field => field.Label == "Error")
                            .Select(field => field.Value)
                            .FirstOrDefault()));
        }

        var rows = entries.Select(entry => new[]
        {
            ProductPresentation.Cell(entry.Id, Emphasis.Muted),
            ProductPresentation.Cell(entry.InstalledVersion ?? "—", Emphasis.Muted),
            ProductPresentation.Cell(entry.AvailableVersion ?? "—"),
            ProductPresentation.Cell(
                entry.Status,
                entry.Status is "failed" or "no-offer"
                    ? Emphasis.Warning
                    : entry.Status == "updated"
                        ? Emphasis.Positive
                        : Emphasis.Muted),
            ProductPresentation.Cell(entry.Detail ?? "—", Emphasis.Muted),
        }).ToArray();
        var fields = new List<ResultField>
        {
            new("Mode", input.Check ? "check" : input.Yes ? "apply" : "preview"),
            new("Runners", entries.Count.ToString(CultureInfo.InvariantCulture)),
            new("Updates", entries.Count(entry => entry.Status == "available")
                .ToString(CultureInfo.InvariantCulture)),
        };
        if (entries.Any(entry => entry.Status == "available") && !input.Check && !input.Yes)
            fields.Add(new ResultField("Next", "rl library runner update --all --yes"));
        return new RichProductResult(
            true,
            fields,
            new PresentationView(
            [
                new FieldsSection(
                    fields.Select(field => PresentedField.Of(field.Label, field.Value))
                        .ToArray())
                {
                    Title = "Runner updates",
                },
                new TableSection(
                    ["Id", "Installed", "Available", "Status", "Detail"], rows)
                {
                    Title = "Update check",
                },
            ]),
            new RunnerUpdateResult(input.Check, entries));
    }

    private async Task<ProductCommandResult> RunnerInstallAsync(
        LibraryRunnerInstallInput input,
        CancellationToken ct)
    {
        var id = input.Id.Trim();
        RunnerCatalogEntry? offer = null;
        if (string.IsNullOrWhiteSpace(input.Url))
        {
            try
            {
                offer = RunnerCatalogLoader.Find(options, id);
            }
            catch (ManagedRunnerException exception)
            {
                return ProductCommandResult.Refusal(exception.Code, exception.Message);
            }

            if (offer is null)
            {
                return ProductCommandResult.Refusal(
                    ManagedRunnerErrors.CatalogEntryNotFound,
                    $"'{id}' is not in the pinned catalog. Pass --url and a checksum for a custom runner.");
            }
        }

        var kind = offer?.Kind ?? input.Kind?.Trim().ToLowerInvariant();
        if (kind is not (LibraryRunnerKinds.Wine or LibraryRunnerKinds.Proton))
        {
            return ProductCommandResult.Refusal(
                ManagedRunnerErrors.Invalid, "Managed runner kind must be wine or proton.");
        }

        if (offer is null)
        {
            if (input.Sha256 is not null && input.Sha512 is not null)
            {
                return ProductCommandResult.Refusal(
                    ManagedRunnerErrors.Invalid, "Pass only one of --sha256 or --sha512.");
            }

            if (input.Sha256 is null && input.Sha512 is null)
            {
                return ProductCommandResult.Refusal(
                    ManagedRunnerErrors.Invalid,
                    "A custom runner needs --url and --sha256 or --sha512.");
            }
        }

        var url = offer?.Url ?? input.Url!;
        var hash = offer?.Hash ?? input.Sha512 ?? input.Sha256!;
        var algorithm = offer?.HashAlgorithm
            ?? (input.Sha512 is not null ? "sha512" : "sha256");
        var version = offer?.Version ?? input.Version;
        var runnersRoot = ManagedRunnerPaths.Root(options);
        var cacheRoot = ManagedRunnerPaths.Cache(options);
        var destination = Path.Combine(runnersRoot, id);
        var next = offer is not null
            ? $"rl library runner install {id} --yes"
            : RunnerInstallCommand(id, kind, url, hash, algorithm, version, input.Replace);
        if (!input.Yes)
        {
            var previewFields = new List<ResultField>
            {
                new("Action", "runner.install"),
                new("Id", id),
                new("Kind", kind),
                new("Url", url),
                new("Checksum", $"{algorithm} {hash}"),
                new("Destination", destination),
                new("Consent", "Re-run with --yes to download and install this runner."),
                new("Next", next),
            };
            return new RichProductResult(
                true, previewFields, ProductPanel("Managed runner preview", previewFields),
                new ManagedRunnerActionResult(
                    false, true, "runner.install", id, destination, null, null, null, next));
        }

        var (managed, error) = await InstallManagedAsync(
            id, kind, version, url, hash, algorithm, input.Replace, ct).ConfigureAwait(false);
        if (error is not null)
            return error;

        var fields = new List<ResultField>
        {
            new("Action", "runner.install"),
            new("Id", managed!.Id),
            new("Kind", managed.Kind),
            new("Version", managed.Version),
            new("Root", managed.Root),
            new("Executable", managed.Executable),
            new("Checksum", $"{managed.HashAlgorithm} {managed.Hash}"),
            new("Next", $"rl library profile set <game> <profile> --runner-id {managed.Id}"),
        };
        return new RichProductResult(
            true, fields, ProductPanel("Managed runner installed", fields),
            new ManagedRunnerActionResult(
                true, false, "runner.install", managed.Id, managed.Root, managed.Executable,
                null, null, $"rl library profile set <game> <profile> --runner-id {managed.Id}"));
    }

    private async Task<(ManagedRunner? Runner, ProductCommandResult? Error)> InstallManagedAsync(
        string id,
        string kind,
        string? version,
        string url,
        string hash,
        string algorithm,
        bool replace,
        CancellationToken ct)
    {
        var runnersRoot = ManagedRunnerPaths.Root(options);
        var cacheRoot = ManagedRunnerPaths.Cache(options);
        var existing = await managedRunners.GetAsync(id, ct).ConfigureAwait(false);
        if (existing is not null && !replace)
        {
            return (null, ProductCommandResult.Refusal(
                ManagedRunnerErrors.Duplicate,
                $"Runner '{id}' is already installed. Pass --replace to reinstall it."));
        }

        ManagedRunner managed;
        try
        {
            managed = await ManagedRunnerInstaller.InstallAsync(
                id,
                kind,
                version,
                url,
                hash,
                algorithm,
                runnersRoot,
                cacheRoot,
                replace,
                ct).ConfigureAwait(false);
        }
        catch (ManagedRunnerException exception)
        {
            return (null, ProductCommandResult.Refusal(exception.Code, exception.Message));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return (null, ProductCommandResult.Refusal(
                ManagedRunnerErrors.InstallFailed, exception.Message));
        }

        if (existing is not null)
            await managedRunners.DeleteAsync(id, ct).ConfigureAwait(false);
        if (!await managedRunners.TryAddAsync(managed, ct).ConfigureAwait(false))
        {
            ManagedRunnerInstaller.Remove(managed, runnersRoot);
            return (null, ProductCommandResult.Refusal(
                ManagedRunnerErrors.InstallFailed,
                $"Runner '{id}' was extracted but its record could not be written."));
        }

        return (managed, null);
    }

    private static string RunnerInstallCommand(
        string id,
        string kind,
        string url,
        string hash,
        string algorithm,
        string? version,
        bool replace) =>
        "rl library runner install " + id + " --kind " + kind
        + " --url " + LibraryText.Quote(url)
        + (algorithm == "sha512" ? " --sha512 " : " --sha256 ") + hash
        + (version is null ? "" : " --runner-version " + LibraryText.Quote(version))
        + (replace ? " --replace" : "")
        + " --yes";

    private async Task<ProductCommandResult> RunnerRemoveAsync(
        LibraryRunnerRemoveInput input,
        CancellationToken ct)
    {
        var id = input.Id.Trim();
        var runner = await managedRunners.GetAsync(id, ct).ConfigureAwait(false);
        if (runner is null)
        {
            return ProductCommandResult.Refusal(
                ManagedRunnerErrors.NotFound, $"No managed runner has id '{id}'.");
        }

        if (!input.Yes)
        {
            return ProductCommandResult.Refusal(
                ManagedRunnerErrors.RemoveConfirmation,
                $"Re-run with --yes to delete managed runner '{id}' from {runner.Root}.");
        }

        var used = (await repository.ListAsync(ct).ConfigureAwait(false))
            .Any(game => game.ProfileList.Any(profile =>
                string.Equals(profile.RunnerId, id, StringComparison.Ordinal)));
        if (used && !input.Force)
        {
            return ProductCommandResult.Refusal(
                ManagedRunnerErrors.InUse,
                $"Runner '{id}' is referenced by a library profile. Pass --force to remove it.");
        }

        var runnersRoot = ManagedRunnerPaths.Root(options);
        try
        {
            ManagedRunnerInstaller.Remove(runner, runnersRoot);
        }
        catch (ManagedRunnerException exception)
        {
            return ProductCommandResult.Refusal(exception.Code, exception.Message);
        }

        if (!await managedRunners.DeleteAsync(id, ct).ConfigureAwait(false))
        {
            return ProductCommandResult.Refusal(
                ManagedRunnerErrors.RemoveFailed,
                $"Runner '{id}' was deleted but its record could not be removed.");
        }

        var fields = new List<ResultField>
        {
            new("Action", "runner.remove"),
            new("Id", id),
            new("Root", runner.Root),
            new("Next", "rl library runner list"),
        };
        return new RichProductResult(
            true, fields, ProductPanel("Managed runner removed", fields),
            new ManagedRunnerActionResult(
                true, false, "runner.remove", id, runner.Root, null, null, null,
                "rl library runner list"));
    }

    private async Task<ProductCommandResult> RunnerListAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var runners = LibraryRunnerDiscovery.Discover(options).ToList();
        foreach (var managed in await managedRunners.ListAsync(ct).ConfigureAwait(false))
        {
            if (runners.Any(runner => runner.Path.Equals(
                managed.Executable, StringComparison.Ordinal)))
                continue;
            runners.Add(new DiscoveredRunner(
                managed.Id,
                managed.Id,
                managed.Kind,
                managed.Executable,
                "managed",
                managed.Version));
        }

        runners = runners
            .OrderBy(runner => runner.Kind, StringComparer.Ordinal)
            .ThenBy(runner => runner.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(runner => runner.Path, StringComparer.Ordinal)
            .ToList();
        var rows = runners.Select(runner => new[]
        {
            ProductPresentation.Cell(runner.Id, Emphasis.Muted),
            ProductPresentation.Cell(runner.Kind, Emphasis.Info),
            ProductPresentation.Cell(runner.Name),
            ProductPresentation.Cell(runner.Source, Emphasis.Muted),
            ProductPresentation.Cell(runner.Path, Emphasis.Muted),
        }).ToArray();
        var fields = new List<ResultField>
        {
            new("Runners", runners.Count.ToString(CultureInfo.InvariantCulture)),
            new("Wine", runners.Count(runner => runner.Kind == LibraryRunnerKinds.Wine)
                .ToString(CultureInfo.InvariantCulture)),
            new("Proton", runners.Count(runner => runner.Kind == LibraryRunnerKinds.Proton)
                .ToString(CultureInfo.InvariantCulture)),
            new("Emulators", runners.Count(runner => runner.Kind == LibraryRunnerKinds.Emulator)
                .ToString(CultureInfo.InvariantCulture)),
        };
        if (runners.Count == 0)
            fields.Add(new ResultField(
                "Detail", "No runners were found. Install Wine, Steam Proton or a runner on PATH."));
        var view = new TableSection(
            ["Id", "Kind", "Name", "Source", "Path"], rows)
        {
            Title = "Discovered runners",
        };
        return new RichProductResult(
            true,
            fields,
            new PresentationView(
            [
                new FieldsSection(
                    fields.Select(field => PresentedField.Of(field.Label, field.Value))
                        .ToArray())
                {
                    Title = "Runners",
                },
                view,
            ]),
            new LibraryRunnerList(runners));
    }

    private async Task<LocalGame?> UpdateProfileAsync(
        string id,
        string profileId,
        Func<LocalLaunchProfile, LocalLaunchProfile> update,
        CancellationToken ct)
    {
        var updated = await repository.UpdateAsync(
            id,
            game =>
            {
                var current = game.FindProfile(profileId);
                if (current is null)
                    return game;
                var replacement = update(current);
                return game with
                {
                    Profiles = game.ProfileList
                        .Select(profile => profile.Id.Equals(current.Id, StringComparison.Ordinal)
                            ? replacement
                            : profile)
                        .ToArray(),
                };
            },
            ct).ConfigureAwait(false);
        return updated?.FindProfile(profileId) is null ? null : updated;
    }

    private Task<LocalGame?> RestoreOverridesAsync(
        string id,
        string profileId,
        IReadOnlyDictionary<string, string?> previous,
        IReadOnlyDictionary<string, string> applied,
        CancellationToken ct) =>
        UpdateProfileAsync(
            id,
            profileId,
            profile =>
            {
                var overrides = new Dictionary<string, string>(
                    profile.DllOverridesOrEmpty, StringComparer.Ordinal);
                foreach (var (dll, value) in applied)
                {
                    if (!overrides.TryGetValue(dll, out var current)
                        || !current.Equals(value, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (previous.TryGetValue(dll, out var before) && before is not null)
                        overrides[dll] = before;
                    else
                        overrides.Remove(dll);
                }

                return profile with
                {
                    DllOverrides = overrides.Count == 0 ? null : overrides,
                };
            },
            ct);

    private static string ComponentApplyCommand(
        string id,
        string kind,
        string profileId,
        string componentId) =>
        $"rl library component apply {id} {kind} --profile {profileId} "
        + $"--component {componentId} --yes";

    private static string ComponentRevertCommand(
        string id,
        string kind,
        string profileId) =>
        $"rl library component revert {id} {kind} --profile {profileId} --yes";

    private static string ComponentStatusCommand(string id, string profileId) =>
        $"rl library component status {id} --profile {profileId}";

    private static IReadOnlyList<string> OverrideLines(
        IReadOnlyDictionary<string, string> overrides) =>
        overrides
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => pair.Key + "=" + pair.Value)
            .ToArray();

    private static string JoinOverrides(IReadOnlyDictionary<string, string> overrides) =>
        overrides.Count == 0
            ? "none"
            : string.Join(
                ';',
                overrides.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                    .Select(pair => pair.Key + "=" + pair.Value));

    private static string JoinOverrides(IReadOnlyList<string> overrides) =>
        overrides.Count == 0 ? "none" : string.Join(", ", overrides);

    private static long VersionKey(string version) =>
        Version.TryParse(version, out var parsed)
            ? parsed.Major * 100_000_000L + parsed.Minor * 1_000_000L + parsed.Build
            : 0;


}

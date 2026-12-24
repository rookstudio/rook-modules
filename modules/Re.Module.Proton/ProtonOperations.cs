using System.Globalization;
using Re.Abi;
using Re.GameKit;
using Re.Module.Sdk;
using Re.Steam;
using Re.Vocab.Core;

namespace Re.Module.Proton;

/// <summary>Adapts Proton discovery, managed archives and Steam mappings into the shared product
/// shape. Mutations are serialized so two commands cannot interleave the managed record.</summary>
internal sealed class ProtonOperations(
    ModuleOptions options,
    Func<SteamEnvironment?> steamProvider,
    ProtonDiscovery discovery,
    Func<ProtonCatalog> catalogProvider,
    ProtonInstaller installer,
    ProtonStateStore state,
    ProtonMappingService mapping,
    ProtonLaunchOptionsService launchOptions) : IProtonOperations
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ProtonMappingService _mapping = mapping;
    private readonly ProtonLaunchOptionsService _launchOptions = launchOptions;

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
                ("proton.list", ProtonListInput) => List(),
                ("proton.catalog", ProtonCatalogInput value) => Catalog(value),
                ("proton.catalog.refresh", ProtonCatalogRefreshInput value) =>
                    await RefreshCatalogAsync(value, ct).ConfigureAwait(false),
                ("proton.catalog.reset", ProtonCatalogResetInput value) => ResetCatalog(value),
                ("proton.cache.clean", ProtonCacheCleanInput value) =>
                    await CleanCacheAsync(value, ct).ConfigureAwait(false),
                ("proton.install", ProtonInstallInput value) =>
                    await InstallAsync(value, ct).ConfigureAwait(false),
                ("proton.update", ProtonUpdateInput value) =>
                    await UpdateAsync(value, ct).ConfigureAwait(false),
                ("proton.remove", ProtonRemoveInput value) =>
                    await RemoveAsync(value, ct).ConfigureAwait(false),
                ("proton.games", ProtonGamesInput) => Games(),
                ("proton.use", ProtonUseInput value) => Use(value),
                ("proton.default", ProtonDefaultInput value) => Default(value),
                ("proton.reset", ProtonResetInput value) => Reset(value),
                ("proton.options", ProtonOptionsInput value) => Options(value),
                _ => ProductCommandResult.Failure(
                    $"Proton operation '{operation}' is not available in this build."),
            };
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return ProductCommandResult.Failure(exception.Message);
        }
    }

    private ProductCommandResult List()
    {
        var steam = steamProvider();
        var tools = discovery.List();
        var fields = new List<ResultField>
        {
            new("Steam", steam is null ? "not found" : steam.Root),
            new("Tools", tools.Count.ToString(CultureInfo.InvariantCulture)),
            new("Tools root", discovery.ToolsRoot.Length == 0 ? "—" : display(discovery.ToolsRoot)),
        };
        var rows = tools.Select(tool => new[]
        {
            ProductPresentation.Cell(tool.Name),
            ProductPresentation.Cell(tool.Source, Emphasis.Muted),
            ProductPresentation.Cell(tool.Version ?? "—", Emphasis.Muted),
            ProductPresentation.Cell(tool.Architecture, Emphasis.Muted),
            ProductPresentation.Cell(
                tool.UpdateAvailable ? "update available" : tool.Managed ? "managed" : "external",
                tool.UpdateAvailable ? Emphasis.Warning : Emphasis.Muted),
        }).ToArray();
        return new RichProductResult(
            true,
            fields,
            ProductPresentation.Table(
                "Proton compatibility tools",
                ["Tool", "Source", "Version", "Arch", "State"],
                rows),
            new ProtonToolsView(tools, steam is not null, steam?.Root, discovery.ToolsRoot));
    }

    private ProductCommandResult Catalog(ProtonCatalogInput input)
    {
        var catalog = catalogProvider();
        var host = input.AllArchitectures
            ? null
            : ProtonArchitectures.Normalize(input.Architecture ?? ProtonArchitectures.Host);
        if (host is not null && !ProtonArchitectures.IsKnown(host))
            throw new InvalidOperationException(
                "Unknown --arch. Use x86_64, x86_64_v3 or aarch64.");
        var search = string.IsNullOrWhiteSpace(input.Search) ? null : input.Search.Trim();
        var entries = catalog.Entries
            .Where(entry => string.IsNullOrWhiteSpace(input.Provider)
                || entry.Provider.Equals(input.Provider.Trim(), StringComparison.OrdinalIgnoreCase))
            .Where(entry => string.IsNullOrWhiteSpace(input.Channel)
                || entry.Channel.Equals(input.Channel.Trim(), StringComparison.OrdinalIgnoreCase))
            .Where(entry => host is null
                || ProtonArchitectures.IsCompatible(host, entry.Architecture))
            .Where(entry => search is null
                || entry.Id.Contains(search, StringComparison.OrdinalIgnoreCase)
                || entry.DisplayName.Contains(search, StringComparison.OrdinalIgnoreCase)
                || entry.Version.Contains(search, StringComparison.OrdinalIgnoreCase)
                || entry.Provider.Contains(search, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var fields = new List<ResultField>
        {
            new("Entries", entries.Length.ToString(CultureInfo.InvariantCulture)),
            new("Source", catalog.Source),
            new("Arch", host ?? "all"),
        };
        if (!string.IsNullOrWhiteSpace(input.Provider))
            fields.Add(new ResultField("Provider", input.Provider.Trim()));
        if (!string.IsNullOrWhiteSpace(input.Channel))
            fields.Add(new ResultField("Channel", input.Channel.Trim()));
        if (!string.IsNullOrWhiteSpace(search))
            fields.Add(new ResultField("Search", search));
        if (entries.Length == 0)
            fields.Add(new ResultField("Detail", "No catalog entry matches this filter."));
        var rows = entries.Select(entry => new[]
        {
            ProductPresentation.Cell(entry.Id),
            ProductPresentation.Cell(entry.Provider, Emphasis.Muted),
            ProductPresentation.Cell(entry.Channel, Emphasis.Muted),
            ProductPresentation.Cell(entry.Architecture, Emphasis.Muted),
            ProductPresentation.Cell(entry.Version, Emphasis.Muted),
            ProductPresentation.Cell(ByteSize(entry.Bytes), Emphasis.Muted),
        }).ToArray();
        return new RichProductResult(
            true,
            fields,
            ProductPresentation.Table(
                "Proton catalog",
                ["Id", "Provider", "Channel", "Arch", "Version", "Size"],
                rows),
            new ProtonCatalogView(entries, catalog.Source));
    }

    private async Task<ProductCommandResult> RefreshCatalogAsync(
        ProtonCatalogRefreshInput input,
        CancellationToken ct)
    {
        var catalog = catalogProvider();
        var hasUrl = !string.IsNullOrWhiteSpace(input.Url);
        var hasFile = !string.IsNullOrWhiteSpace(input.File);
        if (hasUrl == hasFile)
            throw new InvalidOperationException("Pass exactly one of --url or --file.");
        if (string.IsNullOrWhiteSpace(input.Sha512))
            throw new InvalidOperationException("--sha512 is required to pin the catalog.");
        var location = hasUrl ? input.Url!.Trim() : input.File!.Trim();
        if (!input.Yes)
        {
            var previewFields = new List<ResultField>
            {
                new("Action", "catalog.refresh"),
                new("Source", location),
                new("Method", hasUrl ? "url" : "file"),
                new("SHA-512", input.Sha512.Trim().ToLowerInvariant()),
                new("Cache", display(catalog.CachePath)),
                new("Consent", "Re-run with --yes to verify and replace the runtime catalog."),
                new("Next", "rl proton catalog"),
            };
            return new RichProductResult(
                true,
                previewFields,
                ProductPresentation.Panel("Catalog refresh preview", previewFields),
                new ProtonCatalogRefreshResult(
                    true, location, null, 0,
                    "Preview only. Re-run with --yes to verify and cache the catalog."));
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var result = await catalog.RefreshAsync(location, input.Sha512, hasFile, ct)
                .ConfigureAwait(false);
            var fields = new List<ResultField>
            {
                new("Action", "catalog.refresh"),
                new("Entries", result.Entries.ToString(CultureInfo.InvariantCulture)),
                new("Source", result.Source),
                new("Path", result.Path is null ? "—" : display(result.Path)),
                new("Detail", result.Detail),
                new("Next", "rl proton catalog"),
            };
            return new RichProductResult(
                true, fields, ProductPresentation.Panel("Catalog refreshed", fields), result);
        }
        finally
        {
            _gate.Release();
        }
    }

    private ProductCommandResult ResetCatalog(ProtonCatalogResetInput input)
    {
        var catalog = catalogProvider();
        if (!input.Yes)
        {
            var previewFields = new List<ResultField>
            {
                new("Action", "catalog.reset"),
                new("Cache", display(catalog.CachePath)),
                new("Consent", "Re-run with --yes to remove the runtime catalog."),
                new("Next", "rl proton catalog"),
            };
            return new RichProductResult(
                true,
                previewFields,
                ProductPresentation.Panel("Catalog reset preview", previewFields),
                new ProtonCatalogResetResult(
                    false, catalog.CachePath, "Preview only. Re-run with --yes."));
        }

        var removed = catalog.Reset();
        var fields = new List<ResultField>
        {
            new("Action", "catalog.reset"),
            new("Cache", display(catalog.CachePath)),
            new("Removed", removed ? "yes" : "no"),
            new("Source", catalog.Source),
            new("Next", "rl proton catalog"),
        };
        return new RichProductResult(
            true,
            fields,
            ProductPresentation.Panel("Catalog reset", fields),
            new ProtonCatalogResetResult(
                removed,
                catalog.CachePath,
                removed
                    ? "Runtime catalog removed; the embedded or configured catalog is active."
                    : "No runtime catalog was cached."));
    }

    private async Task<ProductCommandResult> CleanCacheAsync(
        ProtonCacheCleanInput input,
        CancellationToken ct)
    {
        var root = ProtonPaths.CacheRoot(options);
        var catalogPath = Path.GetFullPath(ProtonPaths.CatalogCache(options));
        FileInfo[] files = Directory.Exists(root)
            ? Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                .Where(path => !Path.GetFullPath(path).Equals(
                    catalogPath, StringComparison.Ordinal))
                .Select(path => new FileInfo(path))
                .ToArray()
            : [];
        var bytes = files.Sum(file => file.Length);
        if (!input.Yes)
        {
            var previewFields = new List<ResultField>
            {
                new("Action", "cache.clean"),
                new("Files", files.Length.ToString(CultureInfo.InvariantCulture)),
                new("Bytes", bytes.ToString(CultureInfo.InvariantCulture)),
                new("Path", display(root)),
                new("Consent", "Re-run with --yes to delete downloaded archives."),
                new("Next", "rl proton cache clean --yes"),
            };
            return new RichProductResult(
                true,
                previewFields,
                ProductPresentation.Panel("Cache clean preview", previewFields),
                new ProtonCacheCleanResult(
                    true, files.Length, bytes, root,
                    "Preview only. Re-run with --yes to delete the cached downloads."));
        }

        var deleted = 0;
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                file.Delete();
                deleted++;
            }
            catch (Exception exception) when (exception is IOException
                or UnauthorizedAccessException)
            {
                // Keep clearing the rest; the count reports what was removed.
            }
        }

        var fields = new List<ResultField>
        {
            new("Action", "cache.clean"),
            new("Deleted", deleted.ToString(CultureInfo.InvariantCulture)),
            new("Bytes", bytes.ToString(CultureInfo.InvariantCulture)),
            new("Path", display(root)),
            new("Next", "rl proton list"),
        };
        return new RichProductResult(
            true,
            fields,
            ProductPresentation.Panel("Cache cleaned", fields),
            new ProtonCacheCleanResult(
                false, deleted, bytes, root,
                $"Deleted {deleted} downloaded file(s); managed builds and state are untouched."));
    }

    private async Task<ProductCommandResult> InstallAsync(
        ProtonInstallInput input,
        CancellationToken ct)
    {
        var id = input.Id.Trim();
        var entry = ResolveCatalogEntry(input, id);
        if (!input.Yes)
        {
            var preview = new ProtonActionResult(
                true, "install", entry.Id, null, false,
                "Preview only. Re-run with --yes to download and install.");
            var fields = EntryFields(entry, preview);
            fields.Add(new ResultField("Consent", "Re-run with --yes to download the archive."));
            return new RichProductResult(
                true, fields, ProductPresentation.Panel("Proton install preview", fields), preview);
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var installed = await InstallLockedAsync(entry, input.Replace, report: null, ct)
                .ConfigureAwait(false);
            var result = new ProtonActionResult(
                true, "install", installed.Id, installed.Path, true,
                $"Installed {installed.Version} under {installed.Path}.");
            var fields = EntryFields(entry, result);
            fields.Add(new ResultField("Next", "rl proton list"));
            return new RichProductResult(
                true, fields, ProductPresentation.Panel("Proton installed", fields), result);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Installs one offer from the current catalog snapshot for the surface path. The
    /// requested revision is checked again under the shared mutation gate against the pinned
    /// entry and destination scope, and existing builds are never replaced.</summary>
    internal async Task InstallPinnedAsync(
        string itemId,
        string revision,
        Action<string> report,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(report);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            report("Validating offer");
            if (!ProtonOfferIdentity.IsValidRevision(revision))
            {
                throw new SurfaceEditException(
                    "surface.install-stale",
                    "The offer revision must be a 128-character lowercase SHA-512 token.");
            }

            var catalog = catalogProvider();
            var entry = ProtonOfferIdentity.Find(catalog, itemId)
                ?? throw new SurfaceEditException(
                    "surface.item-not-found",
                    "The requested offer is unknown or no longer in the Proton catalog.");
            if (!ProtonArchitectures.IsCompatible(ProtonArchitectures.Host, entry.Architecture))
            {
                throw new SurfaceEditException(
                    "surface.install-incompatible",
                    $"'{entry.DisplayName}' targets {entry.Architecture}; this host is "
                    + ProtonArchitectures.Host + ".");
            }

            var toolsRoot = discovery.ToolsRoot;
            if (string.IsNullOrWhiteSpace(toolsRoot))
            {
                throw new SurfaceEditException(
                    "surface.install-rejected",
                    "No compatibilitytools.d destination is configured; the offer cannot be installed.");
            }

            var expected = ProtonOfferIdentity.Revision(toolsRoot, entry);
            if (!string.Equals(expected, revision, StringComparison.Ordinal))
            {
                throw new SurfaceEditException(
                    "surface.install-stale",
                    "The offer changed since it was read; refresh the surface and try again.");
            }

            var current = state.Read();
            if (ProtonOfferIdentity.IsInstalled(current.Tools, entry))
            {
                throw new SurfaceEditException(
                    "surface.install-installed",
                    $"'{entry.DisplayName}' is already installed; this action never replaces a build.");
            }

            if (Directory.Exists(Path.Combine(toolsRoot, entry.Folder)))
            {
                throw new SurfaceEditException(
                    "surface.install-rejected",
                    $"The destination folder '{entry.Folder}' already exists; this action never replaces a build.");
            }

            await InstallLockedAsync(entry, replace: false, report, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Removes one managed Steam compatibility tool through the reviewed surface path.
    /// Under the shared mutation gate it re-reads discovery, ownership, the exact revision and
    /// current Steam mappings; an in-use or externally owned build is never deleted or remapped
    /// implicitly.</summary>
    internal async Task RemoveManagedAsync(
        string itemId,
        string revision,
        Action<string> report,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(report);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            report("Validating managed build");
            if (!ProtonOfferIdentity.IsValidRevision(revision))
            {
                throw new SurfaceEditException(
                    "surface.remove-stale",
                    "The managed build revision is malformed; refresh the surface and try again.");
            }
            var toolsRoot = discovery.ToolsRoot;
            if (string.IsNullOrWhiteSpace(toolsRoot))
            {
                throw new SurfaceEditException(
                    "surface.remove-rejected",
                    "No compatibilitytools.d destination is configured; the build cannot be removed.");
            }

            var managedSection = itemId.StartsWith(
                ProtonSurfaceProvider.ManagedItemPrefix, StringComparison.Ordinal);
            if (!managedSection
                && !itemId.StartsWith(ProtonSurfaceProvider.ToolItemPrefix, StringComparison.Ordinal))
            {
                throw new SurfaceEditException(
                    "surface.item-not-found",
                    "The requested item is not a Steam compatibility tool.");
            }

            var current = state.Read();
            var tools = discovery.List(catalog: null, checkUpdates: false);
            var snapshot = discovery.SteamSnapshot(tools);
            var rows = ProtonSurfaceProvider.ProjectToolRows(
                tools, managedSection, current, toolsRoot, snapshot);
            var row = rows.Rows.FirstOrDefault(candidate =>
                candidate.ItemId.Equals(itemId, StringComparison.Ordinal))
                ?? throw new SurfaceEditException(
                    "surface.item-not-found",
                    "The managed compatibility tool is no longer present; refresh the surface and try again.");
            if (!string.Equals(row.Package.Revision, revision, StringComparison.Ordinal))
            {
                throw new SurfaceEditException(
                    "surface.remove-stale",
                    "The compatibility tool changed since it was read; refresh the surface and try again.");
            }
            if (!row.Owned)
            {
                throw new SurfaceEditException(
                    "surface.remove-rejected",
                    $"'{row.Title}' is not a managed build owned by Rook in this compatibilitytools.d; refusing to remove it.");
            }
            if (row.InUse || !row.Package.CanRemove)
            {
                throw new SurfaceEditException(
                    "surface.remove-in-use",
                    $"'{row.Title}' is in use by Steam games or Steam's default mapping; change those mappings before removing it.");
            }

            var record = current.Tools.FirstOrDefault(candidate =>
                candidate.Folder.Equals(row.Tool.Folder, StringComparison.OrdinalIgnoreCase)
                && PathsEqual(candidate.Path, row.Tool.Path)
                && (row.Tool.ManagedId is null
                    || candidate.Id.Equals(row.Tool.ManagedId, StringComparison.OrdinalIgnoreCase)))
                ?? throw new SurfaceEditException(
                    "surface.item-not-found",
                    "The managed compatibility tool record is no longer present; refresh the surface and try again.");
            if (!row.Tool.MappingName.Equals(
                    ProtonDiscovery.MappingNameFor(record.Path, record.Folder),
                    StringComparison.Ordinal))
            {
                throw new SurfaceEditException(
                    "surface.remove-stale",
                    "The compatibility tool manifest changed since it was read; refresh the surface and try again.");
            }

            report("Removing managed build");
            installer.Remove(record, toolsRoot);
            current = state.Read();
            var remaining = current.Tools
                .Where(candidate =>
                    !candidate.Id.Equals(record.Id, StringComparison.OrdinalIgnoreCase)
                    && !candidate.Folder.Equals(record.Folder, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            await state.WriteAsync(current with { Tools = remaining }, ct).ConfigureAwait(false);
            report("Completed");
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Applies one reviewed Steam compatibility-tool selection from the surface form.
    /// Under the shared mutation gate it re-reads the live Steam mapping and tool identities,
    /// validates the opaque revision, exact editable field and closed choice, refuses while Steam
    /// is running and then writes through the existing backup and read-back mapping path. It
    /// never accepts a launch-option string, path or free-form tool selector.</summary>
    internal async Task SubmitSteamGameFormAsync(
        SurfaceFormRequest request,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!string.Equals(
                    request.SurfaceId,
                    ProtonSurfaceProvider.SurfaceId,
                    StringComparison.Ordinal))
            {
                throw new SurfaceEditException(
                    "surface.item-not-found",
                    "The requested surface is not the Proton tools surface.");
            }

            if (!ProtonSteamGameForm.TryParseGameItemId(request.ItemId, out var appId))
            {
                throw new SurfaceEditException(
                    "surface.item-not-found",
                    "The requested item is not a Steam game compatibility row.");
            }

            if (steamProvider() is null)
            {
                throw new SurfaceEditException(
                    "surface.item-not-found",
                    "The requested Steam game row is no longer present; refresh the surface and try again.");
            }

            var managed = state.Read();
            var tools = discovery.List(catalog: null, checkUpdates: false);
            var snapshot = discovery.SteamSnapshot(tools);
            var game = snapshot.Games.Games.FirstOrDefault(candidate => candidate.AppId == appId)
                ?? throw new SurfaceEditException(
                    "surface.item-not-found",
                    "The requested Steam game row is no longer present; refresh the surface and try again.");
            var toolRows = ProtonSurfaceProvider.ProjectToolRows(
                tools,
                managedSection: false,
                managed,
                discovery.ToolsRoot,
                snapshot);
            var form = ProtonSteamGameForm.Create(toolRows, snapshot, game);
            if (string.IsNullOrEmpty(request.Revision)
                || !string.Equals(request.Revision, form.Revision, StringComparison.Ordinal))
            {
                throw new SurfaceEditException(
                    "surface.form-stale",
                    "The compatibility mapping changed since it was read; refresh the surface and try again.");
            }

            if (!ProtonSteamGameForm.TryReadValue(
                    request.Values,
                    form,
                    out var value,
                    out var error))
            {
                throw new SurfaceEditException(
                    "surface.form-rejected",
                    error ?? "Choose Steam default or one of the installed compatibility tools.");
            }

            var choice = form.Find(value)
                ?? throw new SurfaceEditException(
                    "surface.form-rejected",
                    "Choose Steam default or one of the installed compatibility tools.");
            if (steamProvider() is { ClientState.Running: true })
            {
                throw new SurfaceEditException(
                    "surface.form-rejected",
                    "Steam is running. Close Steam before changing compatibility mappings; "
                    + "it rewrites config.vdf on exit.");
            }

            if (choice.UnavailableCurrent)
                return;

            try
            {
                _mapping.Apply(appId, choice.Value, global: false);
            }
            catch (SurfaceEditException)
            {
                throw;
            }
            catch (Exception exception) when (exception is InvalidOperationException
                or IOException or UnauthorizedAccessException or FormatException)
            {
                throw new SurfaceEditException(
                    "surface.form-rejected",
                    SteamMappingMessage(exception));
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private static string SteamMappingMessage(Exception exception)
    {
        var message = exception.Message;
        if (message.Contains("Steam is running", StringComparison.OrdinalIgnoreCase))
        {
            return "Steam is running. Close Steam before changing compatibility mappings; "
                + "it rewrites config.vdf on exit.";
        }

        if (message.Contains("Steam was not found", StringComparison.OrdinalIgnoreCase))
            return "Steam was not found; its config.vdf cannot be edited.";
        if (message.Contains("No installed Proton tool", StringComparison.OrdinalIgnoreCase))
        {
            return "The selected compatibility tool is no longer installed; refresh the surface and try again.";
        }

        if (message.Contains("has no manifest", StringComparison.OrdinalIgnoreCase))
        {
            return "The Steam game is no longer installed on this machine; refresh the surface and try again.";
        }

        if (message.Contains("did not read back", StringComparison.OrdinalIgnoreCase))
        {
            return "Steam's config.vdf was written but did not read back the requested mapping.";
        }

        if (message.Contains("could not be read", StringComparison.OrdinalIgnoreCase)
            || message.Contains("could not be parsed", StringComparison.OrdinalIgnoreCase)
            || message.Contains("was not found", StringComparison.OrdinalIgnoreCase))
        {
            return "Steam's config.vdf could not be read or updated; refresh and try again.";
        }

        return "The Steam compatibility mapping could not be applied; refresh and try again.";
    }

    private async Task<ProtonManagedTool> InstallLockedAsync(
        ProtonCatalogEntry entry,
        bool replace,
        Action<string>? report,
        CancellationToken ct)
    {
        var installed = await installer.InstallAsync(entry, replace, ct, report)
            .ConfigureAwait(false);
        report?.Invoke("Recording managed build");
        var current = state.Read();
        var tools = current.Tools
            .Where(tool => !tool.Id.Equals(installed.Id, StringComparison.OrdinalIgnoreCase)
                && !tool.Folder.Equals(installed.Folder, StringComparison.OrdinalIgnoreCase))
            .Append(installed)
            .OrderBy(tool => tool.Id, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        await state.WriteAsync(current with { Tools = tools }, ct).ConfigureAwait(false);
        report?.Invoke("Completed");
        return installed;
    }

    private async Task<ProductCommandResult> UpdateAsync(
        ProtonUpdateInput input,
        CancellationToken ct)
    {
        var catalog = catalogProvider();
        var current = state.Read();
        var selected = input.All
            ? current.Tools
            : input.Id is { Length: > 0 } id
                ? current.Tools.Where(tool => tool.Id.Equals(id, StringComparison.OrdinalIgnoreCase))
                    .ToArray()
                : throw new InvalidOperationException("Pass --all or --id.");
        var plans = new List<(ProtonManagedTool Tool, ProtonCatalogEntry Target, bool Changed)>();
        var skipped = new List<ProtonManagedTool>();
        foreach (var tool in selected)
        {
            var target = catalog.LatestFor(tool);
            if (target is null)
            {
                skipped.Add(tool);
                continue;
            }

            var changed = !target.Id.Equals(tool.Id, StringComparison.OrdinalIgnoreCase)
                || !target.Version.Equals(tool.Version, StringComparison.Ordinal)
                || !target.Sha512.Equals(tool.Sha512, StringComparison.OrdinalIgnoreCase)
                || !Directory.Exists(tool.Path);
            plans.Add((tool, target, changed));
        }

        var preview = input.Check || !input.Yes;
        var oldMappingNames = plans
            .Where(plan => plan.Changed)
            .ToDictionary(
                plan => plan.Tool.Id,
                plan => ProtonDiscovery.MappingNameFor(plan.Tool.Path, plan.Tool.Folder),
                StringComparer.OrdinalIgnoreCase);
        var previewSnapshot = discovery.SteamSnapshot();
        var impacts = plans.Where(plan => plan.Changed).ToDictionary(
            plan => plan.Tool.Id,
            plan => (
                Apps: ExplicitAppsFor(previewSnapshot, oldMappingNames[plan.Tool.Id]),
                Global: previewSnapshot.IsGlobal(oldMappingNames[plan.Tool.Id])),
            StringComparer.OrdinalIgnoreCase);

        var results = new List<ProtonActionResult>();
        foreach (var tool in skipped)
        {
            results.Add(new ProtonActionResult(
                true, "update", tool.Id, tool.Path, false,
                "Not a pinned catalog build; skipped."));
        }
        foreach (var plan in plans)
        {
            if (!plan.Changed)
            {
                results.Add(new ProtonActionResult(
                    true, "update", plan.Tool.Id, plan.Tool.Path, false,
                    "Already current."));
                continue;
            }

            var impact = impacts[plan.Tool.Id];
            var mappingCount = impact.Apps.Length + (impact.Global ? 1 : 0);
            var action = plan.Target.Id.Equals(plan.Tool.Id, StringComparison.OrdinalIgnoreCase)
                ? $"Preview: reinstall {plan.Target.Version}; the managed path is missing or "
                    + "the catalog archive differs."
                : $"Preview: {plan.Target.Version} is the latest {plan.Target.Provider} "
                    + $"{plan.Target.Channel} build; replaces {plan.Tool.Version}.";
            results.Add(new ProtonActionResult(
                true, "update", plan.Tool.Id, plan.Tool.Path, false,
                action
                + (mappingCount == 0
                    ? string.Empty
                    : $" Moves {mappingCount} Steam mapping(s) to {plan.Target.Folder}.")));
        }

        if (preview)
            return UpdateResult(input, results);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (impacts.Values.Any(impact => impact.Apps.Length > 0 || impact.Global)
                && steamProvider() is { ClientState.Running: true })
            {
                throw new InvalidOperationException(
                    "Steam is running. Close Steam before updating a mapped Proton build; "
                    + "its config.vdf must be rewritten.");
            }

            results.Clear();
            var liveSnapshot = discovery.SteamSnapshot();
            var liveImpacts = plans.Where(plan => plan.Changed).ToDictionary(
                plan => plan.Tool.Id,
                plan =>
                {
                    var mapping = ProtonDiscovery.MappingNameFor(
                        plan.Tool.Path, plan.Tool.Folder);
                    return (
                        Mapping: mapping,
                        Apps: ExplicitAppsFor(liveSnapshot, mapping),
                        Global: liveSnapshot.IsGlobal(mapping));
                },
                StringComparer.OrdinalIgnoreCase);
            foreach (var tool in skipped)
            {
                results.Add(new ProtonActionResult(
                    true, "update", tool.Id, tool.Path, false,
                    "Not a pinned catalog build; skipped."));
            }
            foreach (var plan in plans)
            {
                if (!plan.Changed)
                {
                    results.Add(new ProtonActionResult(
                        true, "update", plan.Tool.Id, plan.Tool.Path, false,
                        "Already current."));
                    continue;
                }

                current = state.Read();
                var targetRecord = current.Tools.FirstOrDefault(item =>
                    item.Id.Equals(plan.Target.Id, StringComparison.OrdinalIgnoreCase));
                var needsInstall = targetRecord is null
                    || !targetRecord.Version.Equals(plan.Target.Version, StringComparison.Ordinal)
                    || !targetRecord.Sha512.Equals(plan.Target.Sha512, StringComparison.OrdinalIgnoreCase)
                    || !Directory.Exists(targetRecord.Path);
                if (needsInstall)
                {
                    if (targetRecord is null
                        && Directory.Exists(Path.Combine(discovery.ToolsRoot, plan.Target.Folder)))
                    {
                        throw new InvalidOperationException(
                            $"'{plan.Target.Folder}' already exists but is not a managed build; "
                            + "remove it or install it explicitly.");
                    }
                    targetRecord = await installer.InstallAsync(plan.Target, replace: true, ct)
                        .ConfigureAwait(false);
                }

                var liveImpact = liveImpacts[plan.Tool.Id];
                var targetMapping = ProtonDiscovery.MappingNameFor(
                    targetRecord!.Path, targetRecord.Folder);
                var migrated = 0;
                if (!liveImpact.Mapping.Equals(targetMapping, StringComparison.Ordinal))
                {
                    foreach (var appId in liveImpact.Apps)
                    {
                        if (_mapping.Apply(appId, plan.Target.Folder, global: false).Changed)
                            migrated++;
                    }
                    if (liveImpact.Global
                        && _mapping.Apply(0, plan.Target.Folder, global: true).Changed)
                    {
                        migrated++;
                    }
                }
                if (!PathsEqual(plan.Tool.Path, targetRecord.Path))
                {
                    installer.Remove(plan.Tool, discovery.ToolsRoot);
                }

                current = state.Read();
                var tools = current.Tools
                    .Where(item => !item.Id.Equals(plan.Tool.Id, StringComparison.OrdinalIgnoreCase)
                        && !item.Id.Equals(plan.Target.Id, StringComparison.OrdinalIgnoreCase))
                    .Append(targetRecord!)
                    .OrderBy(item => item.Id, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                await state.WriteAsync(current with { Tools = tools }, ct).ConfigureAwait(false);

                results.Add(new ProtonActionResult(
                    true, "update", plan.Tool.Id, targetRecord?.Path, true,
                    $"Updated to {plan.Target.Version}; removed {plan.Tool.Version}."
                    + (migrated == 0 ? string.Empty : $" Migrated {migrated} Steam mapping(s).")));
            }
        }
        finally
        {
            _gate.Release();
        }

        return UpdateResult(input, results);
    }

    private ProductCommandResult UpdateResult(
        ProtonUpdateInput input,
        IReadOnlyList<ProtonActionResult> results)
    {
        var fields = results
            .Select(result => new ResultField(result.Id, result.Detail ?? "—"))
            .ToList();
        var preview = input.Check || !input.Yes;
        fields.Add(new ResultField("Preview", preview ? "yes" : "no"));
        return new RichProductResult(
            true,
            fields,
            ProductPresentation.Panel("Proton updates", fields),
            new ProtonUpdateView(preview, results));
    }

    private async Task<ProductCommandResult> RemoveAsync(
        ProtonRemoveInput input,
        CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var current = state.Read();
            var tool = current.Tools.FirstOrDefault(item =>
                item.Id.Equals(input.Id, StringComparison.OrdinalIgnoreCase));
            if (tool is null)
                throw new InvalidOperationException($"No managed Proton build has id '{input.Id}'.");
            var mappingName = ProtonDiscovery.MappingNameFor(tool.Path, tool.Folder);
            var snapshot = discovery.SteamSnapshot();
            var mappedApps = ExplicitAppsFor(snapshot, mappingName);
            var globalMapped = snapshot.IsGlobal(mappingName);
            if (!input.Yes)
            {
                var preview = new ProtonActionResult(
                    true, "remove", tool.Id, tool.Path, false,
                    "Preview only. Re-run with --yes to delete the managed directory.");
                var fields = EntryFields(tool, preview);
                if (mappedApps.Length > 0 || globalMapped)
                {
                    fields.Add(new ResultField(
                        "Steam mappings",
                        $"{mappedApps.Length} app(s){(globalMapped ? " and the global default" : string.Empty)}"
                        + " still point at this tool."));
                    fields.Add(new ResultField(
                        "Consent",
                        "Pass --clear-mapping with --yes to clear those mappings first."));
                }
                fields.Add(new ResultField("Consent", "Re-run with --yes to delete the tool."));
                return new RichProductResult(
                    true, fields, ProductPresentation.Panel("Proton remove preview", fields), preview);
            }

            if ((mappedApps.Length > 0 || globalMapped) && !input.ClearMapping)
            {
                throw new InvalidOperationException(
                    $"Steam still maps this tool for {mappedApps.Length} app(s)"
                    + (globalMapped ? " and the global default" : string.Empty)
                    + "; pass --clear-mapping to clear those mappings before removal.");
            }
            var cleared = 0;
            if (input.ClearMapping)
            {
                if (steamProvider() is { ClientState.Running: true })
                {
                    throw new InvalidOperationException(
                        "Steam is running. Close Steam before clearing compatibility mappings.");
                }
                foreach (var appId in mappedApps)
                {
                    _mapping.Apply(appId, null, global: false);
                    cleared++;
                }
                if (globalMapped)
                {
                    _mapping.Apply(0, null, global: true);
                    cleared++;
                }
            }

            installer.Remove(tool, discovery.ToolsRoot);
            var remaining = current.Tools
                .Where(item => !item.Id.Equals(tool.Id, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            await state.WriteAsync(current with { Tools = remaining }, ct).ConfigureAwait(false);
            var result = new ProtonActionResult(
                true, "remove", tool.Id, tool.Path, true, "Removed the managed Proton build.");
            var resultFields = EntryFields(tool, result);
            if (cleared > 0)
                resultFields.Add(new ResultField("Mappings cleared", cleared.ToString(CultureInfo.InvariantCulture)));
            return new RichProductResult(
                true, resultFields,
                ProductPresentation.Panel("Proton removed", resultFields), result);
        }
        finally
        {
            _gate.Release();
        }
    }

    private ProductCommandResult Games()
    {
        var view = discovery.Games();
        var fields = new List<ResultField>
        {
            new("Steam", view.SteamFound ? view.SteamRoot ?? "found" : "not found"),
            new("Games", view.Games.Count.ToString(CultureInfo.InvariantCulture)),
        };
        var rows = view.Games.Select(game => new[]
        {
            ProductPresentation.Cell(game.AppId.ToString(CultureInfo.InvariantCulture), Emphasis.Muted),
            ProductPresentation.Cell(game.Name),
            ProductPresentation.Cell(game.InstallState, Emphasis.Muted),
            ProductPresentation.Cell(
                game.CompatTool ?? "Steam default",
                game.ToolInstalled == false ? Emphasis.Warning : Emphasis.Muted),
            ProductPresentation.Cell(game.LaunchOptions ?? "—", Emphasis.Muted),
            ProductPresentation.Cell(game.Global ? "global" : "per-app", Emphasis.Muted),
        }).ToArray();
        return new RichProductResult(
            true, fields,
            ProductPresentation.Table(
                "Steam compatibility mappings",
                ["Id", "Game", "State", "Tool", "Options", "Scope"], rows),
            view);
    }

    private ProductCommandResult Use(ProtonUseInput input)
    {
        var apps = ResolveApps(input.App);
        if (input.Yes)
        {
            foreach (var appId in apps)
                _mapping.Preview(appId, input.Tool, global: false);
        }
        var items = apps.Select(appId => input.Yes
            ? _mapping.Apply(appId, input.Tool, global: false)
            : _mapping.Preview(appId, input.Tool, global: false)).ToArray();
        return MappingBatchResult(items, preview: !input.Yes);
    }

    private ProductCommandResult Default(ProtonDefaultInput input)
    {
        var tool = input.Tool.Trim().Equals("none", StringComparison.OrdinalIgnoreCase)
            ? null
            : input.Tool;
        var mapping = input.Yes
            ? _mapping.Apply(0, tool, global: true)
            : _mapping.Preview(0, tool, global: true);
        return MappingResult(mapping, preview: !input.Yes);
    }

    private ProductCommandResult Reset(ProtonResetInput input)
    {
        var apps = ResolveApps(input.App);
        if (input.Yes)
        {
            foreach (var appId in apps)
                _mapping.Preview(appId, null, global: false);
        }
        var items = apps.Select(appId => input.Yes
            ? _mapping.Apply(appId, null, global: false)
            : _mapping.Preview(appId, null, global: false)).ToArray();
        return MappingBatchResult(items, preview: !input.Yes);
    }

    private ProductCommandResult Options(ProtonOptionsInput input)
    {
        var set = string.IsNullOrWhiteSpace(input.Set) ? null : input.Set;
        var unset = string.IsNullOrWhiteSpace(input.Unset) ? null : input.Unset;
        var editing = set is not null || unset is not null;
        if (input.Options is not null && (input.Clear || editing))
        {
            throw new InvalidOperationException(
                "Pass either --options, --set/--unset or --clear, not more than one.");
        }
        if (input.Clear && editing)
            throw new InvalidOperationException("Pass either --clear or --set/--unset, not both.");
        if (input.Yes && input.Options is null && !input.Clear && !editing)
            throw new InvalidOperationException("Pass --options, --set/--unset or --clear with --yes.");
        var apps = ResolveApps(input.App);
        var write = input.Yes;
        if (write)
        {
            foreach (var appId in apps)
                _launchOptions.Read(appId, input.User);
        }
        var items = apps.Select(appId =>
        {
            string? target;
            if (input.Clear)
            {
                target = null;
            }
            else if (editing)
            {
                var before = _launchOptions.Read(appId, input.User).Before;
                target = ProtonLaunchOptionSyntax.Edit(before, set, unset);
            }
            else
            {
                target = input.Options;
            }

            return write
                ? _launchOptions.Apply(appId, target, input.User)
                : input.Options is null && !input.Clear && !editing
                    ? _launchOptions.Read(appId, input.User)
                    : _launchOptions.Preview(appId, target, input.User);
        }).ToArray();
        var fields = items.Select(item => new ResultField(
            item.AppId.ToString(CultureInfo.InvariantCulture),
            item.After ?? "—")).ToList();
        fields.Add(new ResultField("Written", write ? "yes" : "no"));
        foreach (var item in items)
        {
            if (item.Warnings is { Count: > 0 } warnings)
            {
                fields.Add(new ResultField(
                    $"Warnings {item.AppId}",
                    string.Join(" ", warnings)));
            }
        }
        var rows = items.Select(item => new[]
        {
            ProductPresentation.Cell(item.AppId.ToString(CultureInfo.InvariantCulture), Emphasis.Muted),
            ProductPresentation.Cell(item.Before ?? "—", Emphasis.Muted),
            ProductPresentation.Cell(item.After ?? "—"),
            ProductPresentation.Cell(
                item.Tokens?.Count.ToString(CultureInfo.InvariantCulture) ?? "0",
                Emphasis.Muted),
            ProductPresentation.Cell(
                item.Warnings?.Count.ToString(CultureInfo.InvariantCulture) ?? "0",
                item.Warnings is { Count: > 0 } ? Emphasis.Warning : Emphasis.Muted),
            ProductPresentation.Cell(item.CommandPreview ?? "—", Emphasis.Muted),
        }).ToArray();
        return new RichProductResult(
            true,
            fields,
            ProductPresentation.Table(
                "Steam launch options",
                ["Id", "Before", "After", "Tokens", "Warnings", "Command"],
                rows),
            new ProtonLaunchOptionsBatchView(!write, items));
    }

    private ProductCommandResult MappingBatchResult(
        IReadOnlyList<ProtonMappingResult> items,
        bool preview)
    {
        var fields = items.Select(item => new ResultField(
            item.AppId.ToString(CultureInfo.InvariantCulture),
            $"{item.Tool ?? "Steam default"}  {(item.Changed ? "changed" : "unchanged")}"))
            .ToList();
        fields.Add(new ResultField("Preview", preview ? "yes" : "no"));
        var rows = items.Select(item => new[]
        {
            ProductPresentation.Cell(item.AppId.ToString(CultureInfo.InvariantCulture), Emphasis.Muted),
            ProductPresentation.Cell(item.Tool ?? "Steam default"),
            ProductPresentation.Cell(item.PreviousTool ?? "—", Emphasis.Muted),
            ProductPresentation.Cell(item.Changed ? "changed" : "unchanged", Emphasis.Muted),
        }).ToArray();
        return new RichProductResult(
            true,
            fields,
            ProductPresentation.Table(
                "Proton mappings", ["Id", "Tool", "Previous", "State"], rows),
            new ProtonMappingBatchView(preview, items));
    }

    private ProductCommandResult MappingResult(ProtonMappingResult result, bool preview)
    {
        var fields = new List<ResultField>
        {
            new("App id", result.AppId == 0 ? "global" : result.AppId.ToString(CultureInfo.InvariantCulture)),
            new("Tool", result.Tool ?? "Steam default"),
            new("Previous", result.PreviousTool ?? "Steam default"),
            new("Changed", result.Changed ? "yes" : "no"),
            new("Config", DisplayText.Home(result.ConfigPath) ?? result.ConfigPath),
        };
        if (preview)
            fields.Add(new ResultField("Preview", "Re-run with --yes to write the mapping."));
        if (result.BackupPath is { } backup)
            fields.Add(new ResultField("Backup", DisplayText.Home(backup) ?? backup));
        fields.Add(new ResultField("Detail", result.Detail));
        return new RichProductResult(
            true, fields,
            ProductPresentation.Panel(
                preview ? "Proton mapping preview" : "Proton mapping", fields),
            result);
    }

    private ProtonCatalogEntry ResolveCatalogEntry(ProtonInstallInput input, string id)
    {
        var catalog = catalogProvider();
        var architecture = string.IsNullOrWhiteSpace(input.Architecture)
            ? ProtonArchitectures.Host
            : ProtonArchitectures.Normalize(input.Architecture);
        if (!ProtonArchitectures.IsKnown(architecture))
            throw new InvalidOperationException(
                "Unknown --arch. Use x86_64, x86_64_v3 or aarch64.");
        if (!ProtonArchitectures.IsCompatible(ProtonArchitectures.Host, architecture))
        {
            throw new InvalidOperationException(
                $"The requested architecture '{architecture}' is not executable on "
                + $"this {ProtonArchitectures.Host} host.");
        }
        if (!string.IsNullOrWhiteSpace(input.Url))
        {
            if (string.IsNullOrWhiteSpace(input.Sha512))
                throw new InvalidOperationException("A custom URL requires --sha512.");
            var folder = string.IsNullOrWhiteSpace(input.Folder) ? id : input.Folder.Trim();
            if (folder.Contains(Path.DirectorySeparatorChar)
                || folder.Contains(Path.AltDirectorySeparatorChar)
                || folder is "." or "..")
            {
                throw new InvalidOperationException("The destination folder is unsafe.");
            }
            return new ProtonCatalogEntry(
                id, id, folder, "custom", input.Version ?? id,
                input.Url.Trim(), input.Sha512.Trim(), 0, "custom", architecture);
        }
        if (id.Equals("latest", StringComparison.OrdinalIgnoreCase))
        {
            var provider = string.IsNullOrWhiteSpace(input.Provider)
                ? throw new InvalidOperationException(
                    "Pass --provider to select the newest catalog build.")
                : input.Provider.Trim();
            var channel = string.IsNullOrWhiteSpace(input.Channel)
                ? "stable"
                : input.Channel.Trim();
            return catalog.LatestFor(provider, channel, architecture)
                ?? throw new InvalidOperationException(
                    $"No pinned {channel} catalog entry exists for provider '{provider}' "
                    + $"on {architecture}.");
        }
        var entry = catalog.Find(id)
            ?? throw new InvalidOperationException(
                $"No pinned Proton catalog entry has id '{id}'. Pass --url and --sha512.");
        if (!ProtonArchitectures.IsCompatible(ProtonArchitectures.Host, entry.Architecture))
        {
            throw new InvalidOperationException(
                $"Catalog entry '{entry.Id}' targets {entry.Architecture}; "
                + $"this host is {ProtonArchitectures.Host}.");
        }
        return entry;
    }

    private static uint[] ExplicitAppsFor(ProtonSteamSnapshot snapshot, string mappingName) =>
        snapshot.ExplicitApps.TryGetValue(mappingName, out var apps)
            ? apps.ToArray()
            : [];

    private static bool PathsEqual(string? left, string? right)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
                return false;
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(left))
                .Equals(
                    Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
                    StringComparison.Ordinal);
        }
        catch (Exception exception) when (exception is ArgumentException
            or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private uint ResolveApp(string selector)
    {
        var value = selector.Trim();
        if (uint.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
            return id;
        var steam = steamProvider();
        if (steam is null)
            throw new InvalidOperationException("Steam was not found.");
        var app = steam.Apps.FirstOrDefault(candidate =>
            candidate.Name.Equals(value, StringComparison.OrdinalIgnoreCase));
        return app?.AppId
            ?? throw new InvalidOperationException($"No installed Steam game matches '{value}'.");
    }

    private uint[] ResolveApps(string selector)
    {
        var values = selector
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (values.Length == 0)
            throw new InvalidOperationException("Pass at least one Steam app id or game name.");
        return values
            .Select(ResolveApp)
            .Distinct()
            .ToArray();
    }

    private static List<ResultField> EntryFields(
        ProtonCatalogEntry entry,
        ProtonActionResult result) =>
    [
        new("Id", entry.Id),
        new("Version", entry.Version),
        new("Channel", entry.Channel),
        new("Provider", entry.Provider),
        new("Arch", entry.Architecture),
        new("Size", ByteSize(entry.Bytes)),
        new("Path", result.Path is null ? "—" : DisplayText.Home(result.Path) ?? result.Path),
        new("Detail", result.Detail),
    ];

    private static List<ResultField> EntryFields(
        ProtonManagedTool tool,
        ProtonActionResult result) =>
    [
        new("Id", tool.Id),
        new("Version", tool.Version),
        new("Provider", tool.Provider),
        new("Channel", tool.Channel),
        new("Arch", tool.Architecture),
        new("Path", DisplayText.Home(tool.Path) ?? tool.Path),
        new("Detail", result.Detail),
    ];

    private static string display(string path) =>
        DisplayText.Home(path) ?? path;

    private static string ByteSize(long bytes)
    {
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB"];
        var value = (double)bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return unit == 0
            ? $"{bytes.ToString(CultureInfo.InvariantCulture)} B"
            : $"{value.ToString("0.##", CultureInfo.InvariantCulture)} {units[unit]}";
    }
}

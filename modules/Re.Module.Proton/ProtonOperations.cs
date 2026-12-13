using System.Globalization;
using Re.Abi;
using Re.GameKit;
using Re.Steam;
using Re.Vocab.Core;

namespace Re.Module.Proton;

/// <summary>Adapts Proton discovery, managed archives and Steam mappings into the shared product
/// shape. Mutations are serialized so two commands cannot interleave the managed record.</summary>
internal sealed class ProtonOperations(
    SteamEnvironment? steam,
    ProtonDiscovery discovery,
    ProtonCatalog catalog,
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
                ("proton.catalog", ProtonCatalogInput) => Catalog(),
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
            ProductPresentation.Cell(
                tool.UpdateAvailable ? "update available" : tool.Managed ? "managed" : "external",
                tool.UpdateAvailable ? Emphasis.Warning : Emphasis.Muted),
        }).ToArray();
        return new RichProductResult(
            true,
            fields,
            ProductPresentation.Table(
                "Proton compatibility tools", ["Tool", "Source", "Version", "State"], rows),
            new ProtonToolsView(tools, steam is not null, steam?.Root, discovery.ToolsRoot));
    }

    private ProductCommandResult Catalog()
    {
        var fields = new List<ResultField>
        {
            new("Entries", catalog.Entries.Count.ToString(CultureInfo.InvariantCulture)),
            new("Source", catalog.Source),
        };
        var rows = catalog.Entries.Select(entry => new[]
        {
            ProductPresentation.Cell(entry.Id),
            ProductPresentation.Cell(entry.Channel, Emphasis.Muted),
            ProductPresentation.Cell(entry.Version, Emphasis.Muted),
            ProductPresentation.Cell(ByteSize(entry.Bytes), Emphasis.Muted),
        }).ToArray();
        return new RichProductResult(
            true,
            fields,
            ProductPresentation.Table(
                "Proton catalog", ["Id", "Channel", "Version", "Size"], rows),
            new ProtonCatalogView(catalog.Entries, catalog.Source));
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
            var installed = await installer.InstallAsync(entry, input.Replace, ct)
                .ConfigureAwait(false);
            var current = state.Read();
            var tools = current.Tools
                .Where(tool => !tool.Id.Equals(installed.Id, StringComparison.OrdinalIgnoreCase)
                    && !tool.Folder.Equals(installed.Folder, StringComparison.OrdinalIgnoreCase))
                .Append(installed)
                .OrderBy(tool => tool.Id, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            await state.WriteAsync(current with { Tools = tools }, ct).ConfigureAwait(false);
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

    private async Task<ProductCommandResult> UpdateAsync(
        ProtonUpdateInput input,
        CancellationToken ct)
    {
        var current = state.Read();
        var selected = input.All
            ? current.Tools
            : input.Id is { Length: > 0 } id
                ? current.Tools.Where(tool => tool.Id.Equals(id, StringComparison.OrdinalIgnoreCase))
                    .ToArray()
                : throw new InvalidOperationException("Pass --all or --id.");
        var latest = catalog.Latest
            ?? throw new InvalidOperationException("The pinned Proton catalog is empty.");
        var latestRecord = current.Tools.FirstOrDefault(tool =>
            tool.Id.Equals(latest.Id, StringComparison.OrdinalIgnoreCase));
        var latestSelected = current.Tools.FirstOrDefault(tool =>
            tool.Id.Equals(latest.Id, StringComparison.OrdinalIgnoreCase)
            && selected.Contains(tool));
        var transitions = selected
            .Where(tool => !tool.Id.Equals(latest.Id, StringComparison.OrdinalIgnoreCase)
                && catalog.Find(tool.Id) is not null)
            .ToArray();
        var skipped = selected
            .Where(tool => !tool.Id.Equals(latest.Id, StringComparison.OrdinalIgnoreCase)
                && catalog.Find(tool.Id) is null)
            .ToArray();
        var moveRequested = latestSelected is not null || transitions.Length > 0;
        var installLatest = moveRequested
            && (latestRecord is null
                || catalog.UpdateAvailable(latestRecord)
                || !Directory.Exists(latestRecord.Path));
        var preview = input.Check || !input.Yes;
        var impacts = transitions
            .Select(tool => (
                Tool: tool,
                Apps: MappedApps(ProtonDiscovery.MappingName(tool.Folder)),
                Global: GlobalMapping(ProtonDiscovery.MappingName(tool.Folder))))
            .ToArray();

        var results = new List<ProtonActionResult>();
        foreach (var tool in skipped)
        {
            results.Add(new ProtonActionResult(
                true, "update", tool.Id, tool.Path, false,
                "Not a pinned catalog build; skipped."));
        }
        if (latestSelected is not null)
        {
            results.Add(installLatest
                ? new ProtonActionResult(
                    true, "update", latestSelected.Id, latestRecord?.Path, false,
                    $"Preview: reinstall {latest.Version}; the catalog archive differs from the "
                    + "managed record.")
                : new ProtonActionResult(
                    true, "update", latestSelected.Id, latestSelected.Path, false,
                    "Already current."));
        }
        foreach (var impact in impacts)
        {
            var mappingCount = impact.Apps.Length + (impact.Global ? 1 : 0);
            results.Add(new ProtonActionResult(
                true, "update", impact.Tool.Id, impact.Tool.Path, false,
                $"Preview: {latest.Version} is the latest catalog build; replaces "
                + $"{impact.Tool.Version}."
                + (mappingCount == 0
                    ? string.Empty
                    : $" Moves {mappingCount} Steam mapping(s) to {latest.Folder}.")));
        }

        if (preview)
            return UpdateResult(input, results);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (impacts.Any(impact => impact.Apps.Length > 0 || impact.Global)
                && steam is { ClientState.Running: true })
            {
                throw new InvalidOperationException(
                    "Steam is running. Close Steam before updating a mapped Proton build; "
                    + "its config.vdf must be rewritten.");
            }
            if (latestRecord is null && installLatest
                && Directory.Exists(Path.Combine(discovery.ToolsRoot, latest.Folder)))
            {
                throw new InvalidOperationException(
                    $"'{latest.Folder}' already exists but is not a managed build; remove it or "
                    + "install it explicitly.");
            }

            var chosen = latestRecord;
            if (installLatest)
            {
                chosen = await installer.InstallAsync(latest, replace: true, ct)
                    .ConfigureAwait(false);
            }

            var migrated = 0;
            foreach (var impact in impacts)
            {
                if (impact.Tool.Folder.Equals(latest.Folder, StringComparison.OrdinalIgnoreCase))
                    continue;
                foreach (var appId in impact.Apps)
                {
                    if (_mapping.Apply(appId, latest.Folder, global: false).Changed)
                        migrated++;
                }
                if (impact.Global && _mapping.Apply(0, latest.Folder, global: true).Changed)
                    migrated++;
            }

            var removed = 0;
            foreach (var tool in transitions)
            {
                if (chosen is not null
                    && tool.Path.Equals(chosen.Path, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                installer.Remove(tool, discovery.ToolsRoot);
                removed++;
            }

            if (installLatest || transitions.Length > 0)
            {
                var transitionIds = transitions
                    .Select(tool => tool.Id)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                var tools = current.Tools
                    .Where(tool => !transitionIds.Contains(tool.Id)
                        && !tool.Id.Equals(latest.Id, StringComparison.OrdinalIgnoreCase))
                    .Append(chosen!)
                    .OrderBy(tool => tool.Id, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                await state.WriteAsync(current with { Tools = tools }, ct).ConfigureAwait(false);
            }

            results.Clear();
            foreach (var tool in skipped)
            {
                results.Add(new ProtonActionResult(
                    true, "update", tool.Id, tool.Path, false,
                    "Not a pinned catalog build; skipped."));
            }
            if (latestSelected is not null)
            {
                results.Add(installLatest
                    ? new ProtonActionResult(
                        true, "update", latestSelected.Id, chosen?.Path, true,
                        $"Updated to {latest.Version}.")
                    : new ProtonActionResult(
                        true, "update", latestSelected.Id, latestSelected.Path, false,
                        "Already current."));
            }
            foreach (var impact in impacts)
            {
                results.Add(new ProtonActionResult(
                    true, "update", impact.Tool.Id, chosen?.Path, true,
                    $"Updated to {latest.Version}; removed {impact.Tool.Version}."
                    + (migrated == 0 ? string.Empty : $" Migrated {migrated} Steam mapping(s).")));
            }
            if (removed == 0 && transitions.Length > 0 && migrated == 0)
            {
                results.Add(new ProtonActionResult(
                    true, "update", latest.Id, chosen?.Path, false,
                    "The old record pointed at the latest folder; retired the duplicate record."));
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
            var mappingName = ProtonDiscovery.MappingName(tool.Folder);
            var mappedApps = MappedApps(mappingName);
            var globalMapped = GlobalMapping(mappingName);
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
                if (steam is { ClientState.Running: true })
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
        if (input.Yes && input.Options is null && !input.Clear)
            throw new InvalidOperationException("Pass --options or --clear with --yes.");
        if (input.Options is not null && input.Clear)
            throw new InvalidOperationException("Pass either --options or --clear, not both.");
        var apps = ResolveApps(input.App);
        var write = input.Yes;
        if (write)
        {
            foreach (var appId in apps)
                _launchOptions.Read(appId, input.User);
        }
        var items = apps.Select(appId => write
            ? _launchOptions.Apply(appId, input.Clear ? null : input.Options, input.User)
            : input.Options is null && !input.Clear
                ? _launchOptions.Read(appId, input.User)
                : _launchOptions.Preview(appId, input.Clear ? null : input.Options, input.User))
            .ToArray();
        var fields = items.Select(item => new ResultField(
            item.AppId.ToString(CultureInfo.InvariantCulture),
            item.Preview
                ? item.Before ?? "—"
                : item.After ?? "—")).ToList();
        fields.Add(new ResultField("Written", write ? "yes" : "no"));
        var rows = items.Select(item => new[]
        {
            ProductPresentation.Cell(item.AppId.ToString(CultureInfo.InvariantCulture), Emphasis.Muted),
            ProductPresentation.Cell(item.Before ?? "—", Emphasis.Muted),
            ProductPresentation.Cell(item.After ?? "—"),
            ProductPresentation.Cell(item.Changed ? "changed" : "unchanged", Emphasis.Muted),
        }).ToArray();
        return new RichProductResult(
            true,
            fields,
            ProductPresentation.Table(
                "Steam launch options", ["Id", "Before", "After", "State"], rows),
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
                input.Url.Trim(), input.Sha512.Trim(), 0);
        }
        return catalog.Find(id)
            ?? throw new InvalidOperationException(
                $"No pinned Proton catalog entry has id '{id}'. Pass --url and --sha512.");
    }

    private uint[] MappedApps(string mappingName)
    {
        if (steam is null)
            return [];
        return steam.Apps
            .Where(app =>
            {
                var configuration = SteamLaunchConfigurationProbe.Inspect(
                    steam.Root, app.AppId, steam.Libraries);
                return !configuration.CompatToolIsGlobal
                    && string.Equals(configuration.CompatTool, mappingName, StringComparison.Ordinal);
            })
            .Select(app => app.AppId)
            .ToArray();
    }

    private bool GlobalMapping(string mappingName)
    {
        if (steam is null)
            return false;
        return string.Equals(
            SteamLaunchConfigurationProbe.Inspect(steam.Root, 0, steam.Libraries).CompatTool,
            mappingName,
            StringComparison.Ordinal);
    }

    private uint ResolveApp(string selector)
    {
        var value = selector.Trim();
        if (uint.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
            return id;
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

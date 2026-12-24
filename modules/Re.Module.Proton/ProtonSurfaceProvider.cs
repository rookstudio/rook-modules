using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Re.Module.Proton.Compatibility;

namespace Re.Module.Proton;

/// <summary>An overview of locally discovered Proton and compatibility tools. Reads share the same
/// discovery snapshot as the commands, never launch a tool, never touch the network and never
/// expose filesystem paths. Game rows carry reviewed selector forms whose writes revalidate the
/// revision, closed choice and Steam/profile safety before using the existing verified paths.
/// Managed builds and the pinned catalog are summarized with clear empty states so the screen
/// stays usable before Steam or any tool is present. When the module supplies an installer,
/// catalog offers can also be installed through the same pinned, verified Proton installer the
/// CLI uses.</summary>
internal sealed class ProtonSurfaceProvider(
    ProtonDiscovery discovery,
    Func<ProtonCatalog> catalogProvider,
    ProtonOperations? operations = null,
    RookRunnerSurface? runners = null) : ISurfacePackageRemover, ISurfaceFormProvider
{
    internal const string SurfaceId = "proton.tools";
    internal const string ToolsSectionId = "proton.tools";
    internal const string ManagedSectionId = "proton.managed";
    internal const string GamesSectionId = "proton.games.steam";
    internal const string CatalogSectionId = "proton.catalog";
    internal const string OffersSectionId = "proton.offers";
    internal const string OffersTitle = "Available builds";
    internal const string TargetSteam = "Steam";
    internal const string ToolItemPrefix = "proton.tool.";
    internal const string ManagedItemPrefix = "proton.managed.";
    internal const string OfferItemPrefix = "proton.offer.";
    internal const string GameItemPrefix = "proton.game.steam.";
    internal const string RookPrefix = "proton.rook.";
    internal const string RookOfferPrefix = "proton.rook.offer.";
    internal const string RookToolPrefix = "proton.rook.tool.";
    internal const int MaxTools = 64;
    private const int MaxTitleLength = 256;
    private const int MaxVersionLength = 128;
    private const int MaxProviderLength = 128;
    private const int MaxChannelLength = 64;
    private const int MaxArchitectureLength = 64;
    private const int MaxTokenLength = 48;

    private static readonly SurfaceGlyph ProtonGlyph = new("Layers")
    {
        Outline = "M12 2 L22 8 L12 14 L2 8 Z",
        Detail = "M2 13 L12 19 L22 13",
        Lift = 2,
    };

    private static readonly SurfaceMount SidebarMount = new("proton.sidebar", SurfaceSlots.Sidebar)
    {
        Title = "Proton",
        Glyph = ProtonGlyph,
    };

    private static readonly SurfaceMount AppBarMount = new("proton.appbar", SurfaceSlots.AppBar)
    {
        Title = "Proton",
        Glyph = ProtonGlyph,
        HiddenByDefault = true,
    };

    private static IReadOnlyList<SurfaceMount> BuildMounts(IReadOnlyList<SurfaceSection> sections)
    {
        var mounts = new List<SurfaceMount>(6)
        {
            SidebarMount,
            AppBarMount,
        };
        AddGameMounts(mounts, sections, GamesSectionId, "proton.games.steam");
        AddGameMounts(mounts, sections, RookRunnerSurface.GamesSectionId, "proton.games.rook");
        return mounts;
    }

    private static void AddGameMounts(
        List<SurfaceMount> mounts,
        IReadOnlyList<SurfaceSection> sections,
        string sectionId,
        string prefix)
    {
        if (!sections.Any(section =>
                string.Equals(section.Id, sectionId, StringComparison.Ordinal)
                && section.Items.Any(item => item.GameId is not null)))
        {
            return;
        }
        mounts.Add(new SurfaceMount(prefix + ".tab", SurfaceSlots.GameTab)
        {
            Title = "Proton",
            SectionId = sectionId,
            Glyph = ProtonGlyph,
        });
        mounts.Add(new SurfaceMount(prefix + ".menu", SurfaceSlots.GameMenu)
        {
            Title = "Proton",
            SectionId = sectionId,
            Glyph = ProtonGlyph,
        });
    }

    /// <inheritdoc />
    public async Task<ModuleSurface> ReadAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var catalog = ReadCatalog();
        var tools = discovery.List(catalog, checkUpdates: catalog is not null);
        var managed = discovery.ManagedState;
        var snapshot = discovery.SteamSnapshot(tools);
        IReadOnlyList<SurfaceSection>? rookSections = null;
        if (runners is not null)
        {
            try
            {
                rookSections = await runners.ReadAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException
                and not StackOverflowException)
            {
                // Rook runner sections are optional; a runner read failure must not hide Steam
                // tools or the pinned Proton catalog.
                _ = exception;
                rookSections = null;
            }
        }

        return ProjectCore(
            tools,
            snapshot.SteamFound,
            catalog,
            managed,
            discovery.ToolsRoot,
            snapshot,
            rookSections);
    }

    /// <inheritdoc />
    public async Task InstallAsync(
        string itemId,
        string revision,
        Action<string> report,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(report);
        if (itemId.StartsWith(RookPrefix, StringComparison.Ordinal))
        {
            if (!itemId.StartsWith(RookOfferPrefix, StringComparison.Ordinal) || runners is null)
            {
                throw new SurfaceEditException(
                    "surface.item-not-found",
                    "The requested Rook runner offer is unknown or unavailable.");
            }
            await runners.InstallAsync(itemId, revision, report, ct).ConfigureAwait(false);
            return;
        }
        if (operations is null)
        {
            throw new NotSupportedException(
                "Package installation is not available for this Proton surface.");
        }

        await operations.InstallPinnedAsync(itemId, revision, report, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task RemoveAsync(
        string itemId,
        string revision,
        Action<string> report,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(report);
        if (itemId.StartsWith(RookPrefix, StringComparison.Ordinal))
        {
            if (!itemId.StartsWith(RookToolPrefix, StringComparison.Ordinal) || runners is null)
            {
                throw new SurfaceEditException(
                    "surface.item-not-found",
                    "The requested Rook runner is unknown or not removable.");
            }
            await runners.RemoveAsync(itemId, revision, report, ct).ConfigureAwait(false);
            return;
        }
        if (itemId.StartsWith(ToolItemPrefix, StringComparison.Ordinal)
            || itemId.StartsWith(ManagedItemPrefix, StringComparison.Ordinal))
        {
            if (operations is null)
            {
                throw new NotSupportedException(
                    "Package removal is not available for this Proton surface.");
            }
            await operations.RemoveManagedAsync(itemId, revision, report, ct)
                .ConfigureAwait(false);
            return;
        }
        throw new SurfaceEditException(
            "surface.item-not-found",
            "The requested item is not a managed compatibility tool.");
    }

    internal static ModuleSurface Project(
        IReadOnlyList<ProtonToolView> tools,
        bool steamFound,
        ProtonCatalog? catalog) =>
        Project(tools, steamFound, catalog, ProtonManagedState.Empty, toolsRoot: string.Empty);

    internal static ModuleSurface Project(
        IReadOnlyList<ProtonToolView> tools,
        bool steamFound,
        ProtonCatalog? catalog,
        ProtonManagedState managed,
        string? toolsRoot) =>
        ProjectCore(
            tools,
            steamFound,
            catalog,
            managed,
            toolsRoot ?? string.Empty,
            ProtonSteamSnapshot.Empty(steamFound, null),
            runners: null);

    private static ModuleSurface ProjectCore(
        IReadOnlyList<ProtonToolView> tools,
        bool steamFound,
        ProtonCatalog? catalog,
        ProtonManagedState managed,
        string toolsRoot,
        ProtonSteamSnapshot snapshot,
        IReadOnlyList<SurfaceSection>? runners)
    {
        var toolRows = ProjectToolRows(
            tools,
            managedSection: false,
            managed,
            toolsRoot,
            snapshot,
            catalog);
        var managedRows = ProjectToolRows(
            tools,
            managedSection: true,
            managed,
            toolsRoot,
            snapshot,
            catalog);
        var sections = new List<SurfaceSection>(8)
        {
            BuildToolsSection(toolRows, managed: false, steamFound),
            BuildToolsSection(managedRows, managed: true, steamFound),
        };
        if (steamFound)
            sections.Add(BuildGamesSection(snapshot, toolRows));
        sections.Add(BuildCatalogSection(catalog));
        sections.Add(BuildOffersSection(catalog, managed, toolsRoot, tools));
        if (runners is { Count: > 0 })
            sections.AddRange(runners);
        return new ModuleSurface(
            SurfaceId,
            "Proton",
            sections)
        {
            Mounts = BuildMounts(sections),
        };
    }

    /// <inheritdoc />
    public Task<ModuleSurface> EditAsync(
        SurfaceEdit edit,
        CancellationToken ct = default) =>
        throw new NotSupportedException("The Proton tools surface is read-only.");

    /// <inheritdoc />
    public Task SubmitAsync(SurfaceFormRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(request);
        if (ProtonSteamGameForm.TryParseGameItemId(request.ItemId, out _))
        {
            if (operations is null)
            {
                throw new SurfaceEditException(
                    "surface.form-rejected",
                    "Compatibility mappings are not available for this Proton surface.");
            }

            return operations.SubmitSteamGameFormAsync(request, ct);
        }

        if (request.ItemId.StartsWith(
                RookRunnerIdentity.GamePrefix,
                StringComparison.Ordinal))
        {
            if (runners is null)
            {
                throw new SurfaceEditException(
                    "surface.item-not-found",
                    "The requested Rook game profile is unknown or unavailable.");
            }

            return runners.SubmitProfileFormAsync(request, ct);
        }

        throw new SurfaceEditException(
            "surface.item-not-found",
            "The requested item does not offer a reviewed form.");
    }

    /// <summary>One installed tool row with the exact identity and revision a removal must
    /// revalidate. It is shared by the read projection and the mutation path.</summary>
    internal sealed record ProtonToolRow(
        ProtonToolView Tool,
        string ItemId,
        string Title,
        string Subtitle,
        SurfacePackage Package,
        bool CanRemove,
        bool InUse,
        bool Owned)
    {
        internal SurfaceItem ToItem() => new(ItemId, Title, Subtitle)
        {
            Package = Package,
        };
    }

    internal sealed record ProtonToolRowSet(
        IReadOnlyList<ProtonToolRow> Rows,
        int Total);

    internal static ProtonToolRowSet ProjectToolRows(
        IReadOnlyList<ProtonToolView> tools,
        bool managedSection,
        ProtonManagedState managed,
        string toolsRoot,
        ProtonSteamSnapshot snapshot,
        ProtonCatalog? catalog = null)
    {
        var prefix = managedSection ? ManagedItemPrefix : ToolItemPrefix;
        var managedByPath = new Dictionary<string, ProtonManagedTool>(StringComparer.Ordinal);
        foreach (var record in managed.Tools)
        {
            if (NormalizePath(record.Path) is { } path)
                managedByPath.TryAdd(path, record);
        }

        var rows = new List<ProtonToolRow>();
        var used = new HashSet<string>(StringComparer.Ordinal);
        var total = 0;
        foreach (var tool in tools)
        {
            if (managedSection && !tool.Managed)
                continue;
            total++;
            if (rows.Count >= MaxTools)
                continue;
            var record = FindOwnedRecord(tool, managedByPath);
            var owned = record is not null
                && ProtonPaths.IsSafeToken(record.Folder)
                && IsUnderRoot(record.Path, toolsRoot)
                && PathsEqual(record.Path, Path.Combine(toolsRoot, record.Folder))
                && PathsEqual(record.Path, tool.Path);
            var global = snapshot.IsGlobal(tool.MappingName);
            var explicitApps = snapshot.ExplicitAppCount(tool.MappingName);
            var mappedGames = snapshot.Games.Games.Count(game =>
                string.Equals(game.CompatTool, tool.MappingName, StringComparison.Ordinal));
            var inUse = global || explicitApps > 0 || mappedGames > 0;
            var canRemove = owned && !inUse;
            var itemId = UniqueId(prefix, tool.Folder, total, used);
            var title = SafeText(tool.DisplayName ?? tool.Name, "Compatibility tool", MaxTitleLength);
            var origin = tool.Source switch
            {
                "managed" => owned ? "managed by Rook" : "managed outside this tools root",
                "steam" => "Steam built-in",
                "custom" => "local custom tool",
                "system" => "system compatibility tool",
                _ => SafeText(tool.Source, "local tool", 64),
            };
            var parts = new List<string>(5)
            {
                origin,
                SafeText(tool.Version, "version unknown", MaxVersionLength),
                SafeText(tool.Architecture, "unknown architecture", 32),
            };
            if (tool.UpdateAvailable)
                parts.Add("update available");
            if (inUse)
            {
                var count = mappedGames > 0 ? mappedGames : explicitApps;
                if (global)
                {
                    parts.Add(count > 0
                        ? $"in use as Steam default by {count} game{(count == 1 ? "" : "s")}"
                        : "in use as Steam default");
                }
                else
                {
                    parts.Add($"in use by {count} game{(count == 1 ? "" : "s")}");
                }
            }
            else if (!owned)
            {
                parts.Add(tool.Managed ? "not owned by Rook" : "not removable");
            }

            var version = SafePackageToken(
                tool.Version ?? tool.DisplayName ?? tool.Name,
                tool.Folder,
                MaxVersionLength);
            var provider = SafePackageToken(tool.Provider, "custom", MaxProviderLength);
            var channel = SafePackageToken(tool.Channel, "custom", MaxChannelLength);
            var architecture = SafePackageToken(tool.Architecture, "unknown", MaxArchitectureLength);
            var compatible = ProtonArchitectures.IsCompatible(
                ProtonArchitectures.Host, tool.Architecture);
            var releaseTag = ProtonReleaseTag.FromUrl(record?.Url);
            if (releaseTag is null
                && catalog is not null
                && !tool.Managed
                && ProtonOfferIdentity.FindInstalledExternalMatch(tool, catalog, toolsRoot)
                    is { } matchedEntry)
            {
                releaseTag = ProtonReleaseTag.Normalize(matchedEntry.ReleaseTag)
                    ?? ProtonReleaseTag.FromUrl(matchedEntry.Url);
            }
            var revision = ToolRevision(itemId, tool, record);
            var package = new SurfacePackage(
                version,
                provider,
                channel,
                architecture,
                0,
                revision,
                compatible,
                Installed: true)
            {
                Target = TargetSteam,
                ReleaseTag = releaseTag,
                CanRemove = canRemove,
            };
            rows.Add(new ProtonToolRow(
                tool,
                itemId,
                title,
                string.Join(" · ", parts),
                package,
                canRemove,
                inUse,
                owned));
        }

        return new ProtonToolRowSet(rows, total);
    }

    private static ProtonManagedTool? FindOwnedRecord(
        ProtonToolView tool,
        Dictionary<string, ProtonManagedTool> managedByPath)
    {
        if (!tool.Managed || tool.Path is null || NormalizePath(tool.Path) is not { } path)
            return null;
        if (!managedByPath.TryGetValue(path, out var record))
            return null;
        if (!record.Folder.Equals(tool.Folder, StringComparison.OrdinalIgnoreCase))
            return null;
        if (tool.ManagedId is { Length: > 0 } id
            && !record.Id.Equals(id, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        return record;
    }

    private static SurfaceSection BuildToolsSection(
        ProtonToolRowSet rowSet,
        bool managed,
        bool steamFound)
    {
        var prefix = managed ? ManagedItemPrefix : ToolItemPrefix;
        var items = rowSet.Rows.Select(row => row.ToItem()).ToList();
        if (rowSet.Total > rowSet.Rows.Count)
            items.Add(new SurfaceItem(prefix + "more.items", $"Showing {MaxTools} of {rowSet.Total}"));
        if (rowSet.Rows.Count == 0)
        {
            items.Add(managed
                ? new SurfaceItem("proton.no-managed-builds", "No managed builds",
                    "No Proton builds installed by Rook were found.")
                : new SurfaceItem("proton.no-tools", "No compatibility tools found", steamFound
                    ? "No Proton or compatibility tools were found in Steam or compatibilitytools.d."
                    : "Steam was not found and no compatibility tools were discovered."));
        }
        return managed
            ? new SurfaceSection(ManagedSectionId, "Managed builds", items)
            : new SurfaceSection(ToolsSectionId, "Compatibility tools", items);
    }

    private static SurfaceSection BuildGamesSection(
        ProtonSteamSnapshot snapshot,
        ProtonToolRowSet toolRows)
    {
        var byMapping = new Dictionary<string, ProtonToolRow>(StringComparer.Ordinal);
        foreach (var row in toolRows.Rows)
        {
            if (!string.IsNullOrWhiteSpace(row.Tool.MappingName))
                byMapping.TryAdd(row.Tool.MappingName, row);
        }

        var items = new List<SurfaceItem>(snapshot.Games.Games.Count);
        foreach (var game in snapshot.Games.Games)
        {
            ProtonToolRow? row = null;
            if (!string.IsNullOrWhiteSpace(game.CompatTool))
                byMapping.TryGetValue(game.CompatTool, out row);
            var subtitle = string.IsNullOrWhiteSpace(game.CompatTool)
                ? "Default"
                : row is not null
                    ? SafeText(row.Tool.DisplayName ?? row.Tool.Name, "Mapped tool", MaxTitleLength)
                        + (game.Global ? " · global default" : string.Empty)
                    : SafeText(game.CompatTool, "Mapped tool", MaxTitleLength)
                        + (game.ToolInstalled == false ? " (not installed)" : string.Empty);
            var form = ProtonSteamGameForm.Create(toolRows, snapshot, game);
            items.Add(new SurfaceItem(
                GameItemPrefix + game.AppId.ToString(CultureInfo.InvariantCulture),
                SafeText(game.Name, $"Steam app {game.AppId}", MaxTitleLength),
                subtitle,
                ProtonSteamGameForm.SteamGameId(game.AppId))
            {
                RelatedItemId = row?.ItemId,
                Form = form.Form,
            });
        }

        return new SurfaceSection(GamesSectionId, "Steam games", items);
    }

    private static SurfaceSection BuildCatalogSection(ProtonCatalog? catalog)
    {
        var items = new List<SurfaceItem>(4);
        if (catalog is null)
        {
            items.Add(new SurfaceItem(
                "proton.catalog-unavailable",
                "Catalog unavailable",
                "The Proton catalog could not be read."));
            return new SurfaceSection(CatalogSectionId, "Catalog summary", items);
        }

        var entries = catalog.Entries;
        if (entries.Count == 0)
        {
            items.Add(new SurfaceItem(
                "proton.no-catalog-offers",
                "No catalog offers",
                "The Proton catalog contains no build offers."));
            return new SurfaceSection(CatalogSectionId, "Catalog summary", items);
        }

        var providers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var compatible = 0;
        var stable = 0;
        var preview = 0;
        var legacy = 0;
        foreach (var entry in entries)
        {
            providers.Add(entry.Provider);
            if (ProtonArchitectures.IsCompatible(ProtonArchitectures.Host, entry.Architecture))
                compatible++;
            switch (entry.Channel)
            {
                case "stable":
                    stable++;
                    break;
                case "preview":
                    preview++;
                    break;
                case "legacy":
                    legacy++;
                    break;
            }
        }

        items.Add(new SurfaceItem(
            "proton.catalog-offers",
            "Catalog offers",
            $"{Format(entries.Count)} offers from {Format(providers.Count)} "
            + (providers.Count == 1 ? "provider" : "providers")));
        items.Add(new SurfaceItem(
            "proton.catalog-compatible",
            "Compatible with this host",
            compatible == 0
                ? $"No offers for {ProtonArchitectures.Host}."
                : $"{Format(compatible)} offers for {ProtonArchitectures.Host}."));

        var channels = new List<string>(3);
        if (stable > 0)
            channels.Add($"{Format(stable)} stable");
        if (preview > 0)
            channels.Add($"{Format(preview)} preview");
        if (legacy > 0)
            channels.Add($"{Format(legacy)} legacy");
        items.Add(new SurfaceItem(
            "proton.catalog-channels",
            "Channels",
            string.Join(" · ", channels)));

        return new SurfaceSection(CatalogSectionId, "Catalog summary", items);
    }

    private static SurfaceSection BuildOffersSection(
        ProtonCatalog? catalog,
        ProtonManagedState managed,
        string? toolsRoot,
        IReadOnlyList<ProtonToolView> tools)
    {
        var items = new List<SurfaceItem>();
        if (catalog is null)
        {
            items.Add(new SurfaceItem(
                "proton.offers-unavailable",
                "Offers unavailable",
                "The Proton catalog could not be read."));
            return new SurfaceSection(OffersSectionId, OffersTitle, items);
        }

        var entries = catalog.Entries;
        if (entries.Count == 0)
        {
            items.Add(new SurfaceItem(
                "proton.no-offers",
                "No available builds",
                "The Proton catalog contains no build offers."));
            return new SurfaceSection(OffersSectionId, OffersTitle, items);
        }

        var indexById = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var indexByFolder = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var latestByKey = new Dictionary<string, ProtonCatalogEntry>(
            StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < entries.Count; index++)
        {
            var entry = entries[index];
            indexById.TryAdd(entry.Id, index);
            indexByFolder.TryAdd(entry.Folder, index);
            latestByKey.TryAdd(
                OfferKey(entry.Provider, entry.Channel, entry.Architecture),
                entry);
        }

        var updates = ComputeUpdateOffers(
            entries,
            indexById,
            indexByFolder,
            latestByKey,
            managed,
            tools);
        var blockedExternalOffers = FindBlockedExternalOffers(entries, tools, toolsRoot);
        foreach (var entry in entries)
        {
            if (blockedExternalOffers.Contains(entry.Id))
                continue;
            var compatible = ProtonArchitectures.IsCompatible(
                ProtonArchitectures.Host,
                entry.Architecture);
            var installed = ProtonOfferIdentity.IsInstalled(managed.Tools, entry);
            var revision = ProtonOfferIdentity.Revision(toolsRoot, entry);
            var version = SafePackageToken(entry.Version, entry.Id, MaxVersionLength);
            var provider = SafePackageToken(entry.Provider, "unknown", MaxProviderLength);
            var channel = SafePackageToken(entry.Channel, "unknown", MaxChannelLength);
            var architecture = SafePackageToken(
                entry.Architecture,
                "unknown",
                MaxArchitectureLength);
            var releaseTag = ProtonReleaseTag.Normalize(entry.ReleaseTag)
                ?? ProtonReleaseTag.FromUrl(entry.Url);
            var updateFrom = installed ? null : updates.GetValueOrDefault(entry.Id);
            var subtitle = new List<string>(6)
            {
                version,
                $"{provider} {channel}",
                architecture,
                ByteSize(Math.Max(0, entry.Bytes)),
            };
            if (!compatible)
                subtitle.Add("incompatible with this host");
            if (installed)
                subtitle.Add("installed");
            else if (updateFrom is not null)
                subtitle.Add($"update for {SafeText(updateFrom, "installed build", MaxVersionLength)}");
            items.Add(new SurfaceItem(
                ProtonOfferIdentity.ItemId(entry),
                SafeText(entry.DisplayName, entry.Id, MaxTitleLength),
                string.Join(" · ", subtitle))
            {
                Package = new SurfacePackage(
                    version,
                    provider,
                    channel,
                    architecture,
                    Math.Max(0, entry.Bytes),
                    revision,
                    compatible,
                    installed)
                {
                    Target = TargetSteam,
                    ReleaseTag = releaseTag,
                    UpdateFrom = updateFrom,
                    CanRemove = false,
                },
            });
        }

        return new SurfaceSection(OffersSectionId, OffersTitle, items);
    }

    private static HashSet<string> FindBlockedExternalOffers(
        IReadOnlyList<ProtonCatalogEntry> entries,
        IReadOnlyList<ProtonToolView> tools,
        string? toolsRoot)
    {
        var blocked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(toolsRoot))
            return blocked;
        foreach (var tool in tools)
        {
            if (tool.Managed)
                continue;
            foreach (var entry in entries)
            {
                if (ProtonOfferIdentity.IsInstalledExternal(tool, entry, toolsRoot))
                    blocked.Add(entry.Id);
            }
        }
        return blocked;
    }

    private static Dictionary<string, string> ComputeUpdateOffers(
        IReadOnlyList<ProtonCatalogEntry> entries,
        Dictionary<string, int> indexById,
        Dictionary<string, int> indexByFolder,
        Dictionary<string, ProtonCatalogEntry> latestByKey,
        ProtonManagedState managed,
        IReadOnlyList<ProtonToolView> tools)
    {
        var offers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var scores = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var tool in tools)
        {
            var architecture = ProtonArchitectures.Normalize(tool.Architecture);
            if (!ProtonArchitectures.IsKnown(architecture)
                || string.IsNullOrWhiteSpace(tool.Provider)
                || string.IsNullOrWhiteSpace(tool.Channel))
            {
                continue;
            }
            var key = OfferKey(tool.Provider, tool.Channel, architecture);
            if (!latestByKey.TryGetValue(key, out var latest)
                || !ProtonArchitectures.IsCompatible(
                    ProtonArchitectures.Host, latest.Architecture)
                || ProtonOfferIdentity.IsInstalled(managed.Tools, latest))
            {
                continue;
            }

            var score = int.MaxValue;
            var candidate = false;
            if (tool.Managed)
            {
                var record = FindCurrentRecord(tool, managed);
                if (record is null)
                    continue;
                if (MatchesEntry(record, latest))
                    continue;
                // Preserve the legacy safety rule: a GE-provider record with a non-GE id is a
                // custom build and is never silently replaced by the pinned GE channel.
                if (record.Provider.Equals("proton-ge", StringComparison.OrdinalIgnoreCase)
                    && !record.Id.StartsWith("ge-proton-", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                candidate = true;
                if (indexById.TryGetValue(record.Id, out var index)
                    || indexByFolder.TryGetValue(record.Folder, out index))
                {
                    score = index;
                }
            }
            else if (indexByFolder.TryGetValue(tool.Folder, out var installedIndex)
                || indexByFolder.TryGetValue(tool.MappingName, out installedIndex))
            {
                var installedEntry = entries[installedIndex];
                if (installedEntry.Id.Equals(latest.Id, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!OfferKey(installedEntry.Provider, installedEntry.Channel,
                        installedEntry.Architecture).Equals(key, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (!indexById.TryGetValue(latest.Id, out var latestIndex)
                    || latestIndex >= installedIndex)
                {
                    continue;
                }
                candidate = true;
                score = installedIndex;
            }
            else if (tool.Version is { } installedTag && latest.ReleaseTag is { } latestTag)
            {
                // Other managers use stable folder names such as “DW-Proton Latest”.
                // Don't guess from that label or treat an unrecognized/newer build as old.
                candidate = IsOlderRelease(installedTag, latestTag);
            }
            if (!candidate)
                continue;

            var display = !string.IsNullOrWhiteSpace(tool.Version)
                ? tool.Version!
                : tool.DisplayName ?? tool.Folder;
            if (!offers.TryGetValue(latest.Id, out var existing)
                || score < scores[latest.Id]
                || (score == scores[latest.Id]
                    && string.CompareOrdinal(display, existing) < 0))
            {
                offers[latest.Id] = display;
                scores[latest.Id] = score;
            }
        }
        return offers;
    }

    // Compare only like-for-like release tags: identical non-numeric components, numeric
    // ordering of version parts and dates. Distinct flavors must not suggest a migration.
    private static bool IsOlderRelease(ReadOnlySpan<char> installed, ReadOnlySpan<char> latest)
    {
        var order = 0;
        while (!installed.IsEmpty && !latest.IsEmpty)
        {
            var left = installed.IndexOfAnyInRange('0', '9');
            var right = latest.IndexOfAnyInRange('0', '9');
            if (left < 0 || right < 0)
                return order < 0 && installed.Equals(latest, StringComparison.OrdinalIgnoreCase);
            if (!installed[..left].Equals(latest[..right], StringComparison.OrdinalIgnoreCase))
                return false;
            installed = installed[left..];
            latest = latest[right..];
            left = installed.IndexOfAnyExceptInRange('0', '9');
            right = latest.IndexOfAnyExceptInRange('0', '9');
            if (left < 0) left = installed.Length;
            if (right < 0) right = latest.Length;
            if (order == 0)
                order = CultureInfo.InvariantCulture.CompareInfo.Compare(installed[..left], latest[..right], CompareOptions.NumericOrdering);
            installed = installed[left..];
            latest = latest[right..];
        }
        return installed.IsEmpty && latest.IsEmpty && order < 0;
    }

    private static ProtonManagedTool? FindCurrentRecord(ProtonToolView tool, ProtonManagedState managed)
    {
        foreach (var record in managed.Tools)
        {
            if (record.Folder.Equals(tool.Folder, StringComparison.OrdinalIgnoreCase)
                && PathsEqual(record.Path, tool.Path)
                && (tool.ManagedId is null
                    || record.Id.Equals(tool.ManagedId, StringComparison.OrdinalIgnoreCase)))
            {
                return record;
            }
        }
        return null;
    }

    private static bool MatchesEntry(ProtonManagedTool record, ProtonCatalogEntry entry) =>
        record.Id.Equals(entry.Id, StringComparison.OrdinalIgnoreCase)
        && record.Folder.Equals(entry.Folder, StringComparison.Ordinal)
        && record.Version.Equals(entry.Version, StringComparison.Ordinal)
        && record.Sha512.Equals(entry.Sha512, StringComparison.OrdinalIgnoreCase)
        && record.Provider.Equals(entry.Provider, StringComparison.OrdinalIgnoreCase)
        && record.Channel.Equals(entry.Channel, StringComparison.OrdinalIgnoreCase)
        && record.Architecture.Equals(entry.Architecture, StringComparison.OrdinalIgnoreCase);

    private static string OfferKey(string provider, string channel, string architecture) =>
        provider.Trim().ToLowerInvariant()
        + "\u001f" + channel.Trim().ToLowerInvariant()
        + "\u001f" + ProtonArchitectures.Normalize(architecture);

    private static string ToolRevision(
        string itemId,
        ProtonToolView tool,
        ProtonManagedTool? record)
    {
        var builder = new StringBuilder(512);
        Append(builder, "proton-tool-v1");
        Append(builder, itemId);
        Append(builder, TargetSteam);
        Append(builder, tool.Folder);
        Append(builder, tool.MappingName);
        Append(builder, tool.Source);
        Append(builder, tool.DisplayName ?? string.Empty);
        Append(builder, tool.Version ?? string.Empty);
        Append(builder, tool.Architecture);
        Append(builder, tool.Provider);
        Append(builder, tool.Channel);
        Append(builder, tool.Path ?? string.Empty);
        Append(builder, tool.Managed ? "managed" : "external");
        if (record is not null)
        {
            Append(builder, record.Id);
            Append(builder, record.Folder);
            Append(builder, record.Version);
            Append(builder, record.Sha512);
            Append(builder, record.Provider);
            Append(builder, record.Channel);
            Append(builder, record.Architecture);
            Append(builder, record.Path);
        }
        return Convert.ToHexString(SHA512.HashData(Encoding.UTF8.GetBytes(builder.ToString())))
            .ToLowerInvariant();
    }

    private static void Append(StringBuilder builder, string? value)
    {
        var text = value ?? string.Empty;
        builder.Append(text.Length.ToString(CultureInfo.InvariantCulture))
            .Append(':')
            .Append(text)
            .Append('\n');
    }

    private static bool PathsEqual(string? left, string? right)
    {
        var a = NormalizePath(left);
        var b = NormalizePath(right);
        return a is not null && b is not null && a.Equals(b, StringComparison.Ordinal);
    }

    private static string? NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
        catch (Exception exception) when (exception is ArgumentException
            or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static bool IsUnderRoot(string? path, string? root)
    {
        var full = NormalizePath(path);
        var basePath = NormalizePath(root);
        if (full is null || basePath is null)
            return false;
        return full.StartsWith(
            basePath + Path.DirectorySeparatorChar,
            StringComparison.Ordinal);
    }

    private ProtonCatalog? ReadCatalog()
    {
        try
        {
            return catalogProvider();
        }
        catch (Exception exception) when (exception is InvalidOperationException
            or System.Text.Json.JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string UniqueId(
        string prefix,
        string? value,
        int index,
        HashSet<string> used)
    {
        var token = SafeToken(value, index);
        var id = prefix + token;
        if (used.Add(id))
            return id;
        var suffix = 2;
        while (!used.Add(id = prefix + token + "-" + suffix.ToString(CultureInfo.InvariantCulture)))
            suffix++;
        return id;
    }

    private static string SafeToken(string? value, int index)
    {
        var builder = new StringBuilder(MaxTokenLength);
        if (!string.IsNullOrWhiteSpace(value))
        {
            foreach (var character in value.Trim())
            {
                if (builder.Length >= MaxTokenLength)
                    break;
                if (char.IsAsciiLetterOrDigit(character) || character is '-' or '_')
                    builder.Append(char.ToLowerInvariant(character));
                else
                    builder.Append('-');
            }
        }
        var token = builder.ToString().Trim('-', '_');
        return token.Length == 0
            ? "item-" + index.ToString(CultureInfo.InvariantCulture)
            : token;
    }

    private static string SafeText(string? value, string fallback, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Contains('/') || value.Contains('\\'))
            return fallback;
        var cleaned = value.Any(char.IsControl)
            ? new string(value.Where(character => !char.IsControl(character)).ToArray()).Trim()
            : value.Trim();
        if (cleaned.Length == 0)
            return fallback;
        if (cleaned.Length <= maxLength)
            return cleaned;
        var truncated = cleaned[..maxLength].TrimEnd();
        return truncated.Length == 0 ? fallback : truncated;
    }

    private static string SafePackageToken(string? value, string fallback, int maxLength)
    {
        var text = SafeText(value, fallback, maxLength);
        var builder = new StringBuilder(Math.Min(text.Length, maxLength));
        foreach (var character in text)
        {
            if (builder.Length >= maxLength)
                break;
            if (char.IsAsciiLetterOrDigit(character) || character is '_' or '-' or ':' or '.')
                builder.Append(character);
            else
                builder.Append('-');
        }
        var token = builder.ToString().TrimEnd(':', '.');
        while (token.Contains("..", StringComparison.Ordinal))
            token = token.Replace("..", ".", StringComparison.Ordinal);
        token = token.TrimEnd(':', '.');
        return token.Length == 0 ? "offer" : token;
    }

    private static string Format(int value) =>
        value.ToString(CultureInfo.InvariantCulture);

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

/// <summary>Stable identity and exact installation checks for catalog offers. The revision is an
/// opaque SHA-512 over the pinned catalog fields and the destination scope; it never carries a
/// path or URL into UI data and is recomputed from live state at execution time.</summary>
internal static class ProtonOfferIdentity
{
    private const string ItemPrefix = "proton.offer.";

    internal static string ItemId(ProtonCatalogEntry entry) =>
        ItemPrefix + entry.Id.ToLowerInvariant();

    internal static ProtonCatalogEntry? Find(ProtonCatalog catalog, string? itemId)
    {
        if (string.IsNullOrWhiteSpace(itemId)
            || !itemId.StartsWith(ItemPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        var token = itemId[ItemPrefix.Length..];
        if (!ProtonPaths.IsSafeToken(token))
            return null;
        return catalog.Entries.FirstOrDefault(entry =>
            entry.Id.Equals(token, StringComparison.OrdinalIgnoreCase)
            && string.Equals(ItemId(entry), itemId, StringComparison.Ordinal));
    }

    internal static bool IsValidRevision(string? revision) =>
        revision is { Length: 128 }
        && revision.All(character =>
            character is >= 'a' and <= 'f' or >= '0' and <= '9');

    internal static string Revision(string? toolsRoot, ProtonCatalogEntry entry)
    {
        var builder = new StringBuilder(512);
        Append(builder, "proton-offer-v1");
        Append(builder, entry.Id);
        Append(builder, entry.DisplayName);
        Append(builder, entry.Folder);
        Append(builder, entry.Channel);
        Append(builder, entry.Version);
        Append(builder, entry.Url);
        Append(builder, entry.Sha512);
        Append(builder, entry.Bytes.ToString(CultureInfo.InvariantCulture));
        Append(builder, entry.Provider);
        Append(builder, entry.Architecture);
        Append(builder, DestinationScope(toolsRoot));
        return Convert.ToHexString(SHA512.HashData(Encoding.UTF8.GetBytes(builder.ToString())))
            .ToLowerInvariant();
    }

    internal static bool IsInstalled(
        IReadOnlyList<ProtonManagedTool> tools,
        ProtonCatalogEntry entry)
    {
        foreach (var tool in tools)
        {
            if (!tool.Id.Equals(entry.Id, StringComparison.OrdinalIgnoreCase)
                || !tool.Folder.Equals(entry.Folder, StringComparison.Ordinal)
                || !tool.Version.Equals(entry.Version, StringComparison.Ordinal)
                || !tool.Sha512.Equals(entry.Sha512, StringComparison.OrdinalIgnoreCase)
                || !tool.Architecture.Equals(entry.Architecture, StringComparison.OrdinalIgnoreCase)
                || !tool.Provider.Equals(entry.Provider, StringComparison.OrdinalIgnoreCase)
                || !tool.Channel.Equals(entry.Channel, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (Directory.Exists(tool.Path))
                return true;
        }

        return false;
    }

    internal static ProtonCatalogEntry? FindInstalledExternalMatch(
        ProtonToolView tool,
        ProtonCatalog catalog,
        string? toolsRoot)
    {
        foreach (var entry in catalog.Entries)
        {
            if (IsInstalledExternal(tool, entry, toolsRoot))
                return entry;
        }

        return null;
    }

    /// <summary>True only when a discovered non-managed tool physically occupies this catalog
    /// entry's exact destination directory and its own catalog identity (folder, version and
    /// catalog id) matches the entry. Tools in other folders, system/Steam libraries or a
    /// version-only match never suppress an offer; ownership stays whatever discovery found.</summary>
    internal static bool IsInstalledExternal(
        ProtonToolView tool,
        ProtonCatalogEntry entry,
        string? toolsRoot)
    {
        if (tool.Managed
            || string.IsNullOrWhiteSpace(tool.Path)
            || string.IsNullOrWhiteSpace(toolsRoot)
            || !ProtonPaths.IsSafeToken(entry.Folder)
            || !string.Equals(tool.Folder, entry.Folder, StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(tool.Version)
            || !string.Equals(tool.Version, entry.Version, StringComparison.Ordinal))
        {
            return false;
        }

        if (tool.CatalogId is { Length: > 0 } catalogId
            && !catalogId.Equals(entry.Id, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return PathsEqual(tool.Path, Path.Combine(toolsRoot, entry.Folder));
    }

    private static bool PathsEqual(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
            return false;
        try
        {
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

    private static string DestinationScope(string? toolsRoot)
    {
        if (string.IsNullOrWhiteSpace(toolsRoot))
            return string.Empty;
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(toolsRoot));
        }
        catch (Exception exception) when (exception is ArgumentException
            or NotSupportedException
            or PathTooLongException)
        {
            return toolsRoot.Trim();
        }
    }

    private static void Append(StringBuilder builder, string? value)
    {
        var text = value ?? string.Empty;
        builder.Append(text.Length.ToString(CultureInfo.InvariantCulture))
            .Append(':')
            .Append(text)
            .Append('\n');
    }
}

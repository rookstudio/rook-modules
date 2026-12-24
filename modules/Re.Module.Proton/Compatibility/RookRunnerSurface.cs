using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Re.Abi;
using Re.Module.Sdk;
using Re.Product;

namespace Re.Module.Proton.Compatibility;

/// <summary>Data-only surface for Rook-managed Wine and Proton runners. It reads the same
/// managed-runner records and pinned runner catalog the compatibility commands use, never
/// launches a runner, never exposes filesystem paths or download URLs, and routes every
/// mutation through the existing verified installer and ownership checks.</summary>
internal sealed class RookRunnerSurface
{
    internal const string ToolsSectionId = "proton.rook.tools";
    internal const string OffersSectionId = "proton.rook.offers";
    internal const string GamesSectionId = "proton.games.rook";
    internal const string ToolsTitle = "Rook runners";
    internal const string OffersTitle = "Available builds";
    internal const string GamesTitle = "Rook games";
    internal const string PackageTarget = "Rook";
    internal const int MaxGames = 512;

    private readonly ILibraryRecipeAuthority _repository;
    private readonly ILibraryProfileRunnerAuthority? _runnerAuthority;
    private readonly ModuleOptions _options;
    private readonly ManagedRunnerRepository _runners;
    private readonly SemaphoreSlim _gate = new(1, 1);

    internal RookRunnerSurface(
        IStore store,
        ILibraryRecipeAuthority repository,
        ModuleOptions options)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(options);
        _repository = repository;
        _runnerAuthority = repository as ILibraryProfileRunnerAuthority;
        _options = options;
        _runners = new ManagedRunnerRepository(store);
    }

    internal async Task<IReadOnlyList<SurfaceSection>> ReadAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var runnersRoot = TryRunnersRoot();
        var runners = await TryListRunnersAsync(ct).ConfigureAwait(false);
        var recipes = await TryListRecipesAsync(ct).ConfigureAwait(false);
        var catalog = TryLoadCatalog(out var catalogFailed);
        var usage = CountUsage(recipes);
        return
        [
            BuildToolsSection(runners, catalog, runnersRoot, usage),
            BuildOffersSection(catalog, catalogFailed, runners, runnersRoot),
            BuildGamesSection(recipes, runners, catalog),
        ];
    }

    internal async Task InstallAsync(
        string itemId,
        string revision,
        Action<string> report,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(report);
        ct.ThrowIfCancellationRequested();
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            report("Validating offer");
            if (!RookRunnerIdentity.IsValidRevision(revision))
            {
                throw new SurfaceEditException(
                    "surface.install-stale",
                    "The offer revision must be a 128-character lowercase SHA-512 token.");
            }

            RunnerCatalog catalog;
            try
            {
                catalog = RunnerCatalogLoader.Load(_options);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                throw new SurfaceEditException(
                    "surface.install-rejected",
                    "The Rook runner catalog could not be read.");
            }

            var offer = RookRunnerIdentity.EligibleOffers(catalog)
                .FirstOrDefault(candidate => string.Equals(candidate.Id, itemId, StringComparison.Ordinal));
            if (offer is null)
            {
                throw new SurfaceEditException(
                    "surface.item-not-found",
                    "The requested Rook runner offer is unknown or no longer in the runner catalog.");
            }

            var entry = offer.Entry;
            var metadata = RookRunnerIdentity.Describe(entry);
            if (!ProtonArchitectures.IsCompatible(
                ProtonArchitectures.Host,
                metadata.Architecture))
            {
                throw new SurfaceEditException(
                    "surface.install-incompatible",
                    $"'{metadata.Title}' targets {metadata.Architecture}; this host is "
                    + ProtonArchitectures.Host + ".");
            }

            string runnersRoot;
            string cacheRoot;
            try
            {
                runnersRoot = ManagedRunnerPaths.Root(_options);
                cacheRoot = ManagedRunnerPaths.Cache(_options);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                throw new SurfaceEditException(
                    "surface.install-rejected",
                    "Rook runner storage is not configured; the offer cannot be installed.");
            }

            var expected = RookRunnerIdentity.OfferRevision(entry, runnersRoot);
            if (!string.Equals(expected, revision, StringComparison.Ordinal))
            {
                throw new SurfaceEditException(
                    "surface.install-stale",
                    "The offer changed since it was read; refresh the surface and try again.");
            }

            report("Checking destination");
            if (await _runners.GetAsync(entry.Id, ct).ConfigureAwait(false) is not null)
            {
                throw new SurfaceEditException(
                    "surface.install-installed",
                    $"'{metadata.Title}' is already installed; this action never replaces a runner.");
            }

            var destination = Path.Combine(runnersRoot, entry.Id);
            if (Directory.Exists(destination) || File.Exists(destination))
            {
                throw new SurfaceEditException(
                    "surface.install-rejected",
                    $"A runner directory for '{metadata.Title}' already exists; this action never replaces a runner.");
            }

            report("Downloading and verifying archive");
            ManagedRunner managed;
            try
            {
                managed = await ManagedRunnerInstaller.InstallAsync(
                    entry.Id,
                    entry.Kind,
                    entry.Version,
                    entry.Url,
                    entry.Hash,
                    entry.HashAlgorithm,
                    runnersRoot,
                    cacheRoot,
                    replace: false,
                    ct).ConfigureAwait(false);
            }
            catch (ManagedRunnerException exception)
            {
                throw MapInstallError(exception, metadata.Title);
            }

            report("Recording managed runner");
            bool recorded;
            try
            {
                recorded = await _runners.TryAddAsync(managed, ct).ConfigureAwait(false);
            }
            catch
            {
                TryRemove(managed, runnersRoot);
                throw;
            }

            if (!recorded)
            {
                TryRemove(managed, runnersRoot);
                throw new SurfaceEditException(
                    "surface.install-installed",
                    $"'{metadata.Title}' appeared while it was being installed; this action never replaces a runner.");
            }

            report("Completed");
        }
        finally
        {
            _gate.Release();
        }
    }

    internal async Task RemoveAsync(
        string itemId,
        string revision,
        Action<string> report,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(report);
        ct.ThrowIfCancellationRequested();
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            report("Validating runner");
            if (!RookRunnerIdentity.IsValidRevision(revision))
            {
                throw new SurfaceEditException(
                    "surface.remove-stale",
                    "The runner revision must be a 128-character lowercase SHA-512 token.");
            }

            var runners = await _runners.ListAsync(ct).ConfigureAwait(false);
            var candidates = runners.Where(candidate =>
                string.Equals(
                    RookRunnerIdentity.ToolItemId(candidate.Id),
                    itemId,
                    StringComparison.Ordinal)).ToArray();
            if (candidates.Length == 0)
            {
                throw new SurfaceEditException(
                    "surface.item-not-found",
                    "The requested installed Rook runner was not found.");
            }

            string runnersRoot;
            try
            {
                runnersRoot = ManagedRunnerPaths.Root(_options);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                throw new SurfaceEditException(
                    "surface.remove-rejected",
                    "Rook runner storage is not configured; the runner cannot be removed.");
            }

            var runner = candidates.FirstOrDefault(candidate =>
                string.Equals(
                    RookRunnerIdentity.ToolRevision(candidate, runnersRoot),
                    revision,
                    StringComparison.Ordinal));
            if (runner is null)
            {
                throw new SurfaceEditException(
                    "surface.remove-stale",
                    "The installed runner changed since it was read; refresh the surface and try again.");
            }

            if (!RookRunnerIdentity.OwnsRoot(runner, runnersRoot))
            {
                throw new SurfaceEditException(
                    "surface.remove-rejected",
                    "The runner directory is not owned by Rook; refusing to remove it.");
            }

            report("Checking usage");
            IReadOnlyList<LocalGame> recipes;
            try
            {
                recipes = await _repository.ListAsync(ct).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                throw new SurfaceEditException(
                    "surface.remove-rejected",
                    "Could not verify which games use this runner; refusing to remove it.");
            }

            var usedBy = recipes.Count(game => game.ProfileList.Any(profile =>
                string.Equals(
                    profile.RunnerId?.Trim(),
                    runner.Id,
                    StringComparison.Ordinal)));
            if (usedBy > 0)
            {
                throw new SurfaceEditException(
                    "surface.remove-in-use",
                    $"'{runner.Id}' is still used by {usedBy.ToString(CultureInfo.InvariantCulture)} "
                    + (usedBy == 1 ? "game" : "games")
                    + "; change those profiles before removing it.");
            }

            report("Removing runner");
            try
            {
                ManagedRunnerInstaller.Remove(runner, runnersRoot);
            }
            catch (ManagedRunnerException)
            {
                throw new SurfaceEditException(
                    "surface.remove-failed",
                    $"Could not remove '{runner.Id}' from the Rook runner folder.");
            }

            if (!await _runners.DeleteAsync(runner.Id, CancellationToken.None)
                .ConfigureAwait(false))
            {
                throw new SurfaceEditException(
                    "surface.remove-failed",
                    $"The runner files for '{runner.Id}' were removed, but its record could not be removed.");
            }

            report("Completed");
        }
        finally
        {
            _gate.Release();
        }
    }

    internal async Task SubmitProfileFormAsync(
        SurfaceFormRequest request,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();
        if (!string.Equals(
                request.SurfaceId,
                ProtonSurfaceProvider.SurfaceId,
                StringComparison.Ordinal))
        {
            throw new SurfaceEditException(
                "surface.item-not-found",
                "The requested surface is not the Proton tools surface.");
        }

        if (_runnerAuthority is null)
        {
            throw new SurfaceEditException(
                "surface.form-rejected",
                "Changing a Rook profile runner is not available.");
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            IReadOnlyList<LocalGame> recipes;
            try
            {
                recipes = await _repository.ListAsync(ct).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                throw new SurfaceEditException(
                    "surface.form-rejected",
                    "Local game profiles could not be read; try again.");
            }

            IReadOnlyList<ManagedRunner> runners;
            try
            {
                runners = await _runners.ListAsync(ct).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                throw new SurfaceEditException(
                    "surface.form-rejected",
                    "Installed Rook runners could not be read; try again.");
            }

            var rows = ProjectGameRows(recipes, runners, TryLoadCatalog(out _), TryRunnersRoot());
            var row = rows.FirstOrDefault(candidate =>
                string.Equals(candidate.ItemId, request.ItemId, StringComparison.Ordinal));
            var form = row?.Form;
            if (row is null || form is null)
            {
                throw new SurfaceEditException(
                    "surface.item-not-found",
                    "The requested Rook game profile is no longer present; refresh the surface and try again.");
            }

            if (string.IsNullOrEmpty(request.Revision)
                || !string.Equals(request.Revision, form.Revision, StringComparison.Ordinal))
            {
                throw new SurfaceEditException(
                    "surface.form-stale",
                    "The Rook profile changed since it was read; refresh the surface and try again.");
            }

            if (!ProtonRookProfileForm.TryReadValue(
                    request.Values,
                    form,
                    out var value,
                    out var error))
            {
                throw new SurfaceEditException(
                    "surface.form-rejected",
                    error ?? "Choose the default runner or one of the installed Rook runners.");
            }

            var choice = form.Find(value)
                ?? throw new SurfaceEditException(
                    "surface.form-rejected",
                    "Choose the default runner or one of the installed Rook runners.");
            if (choice.UnavailableCurrent)
                return;

            var targetRunnerId = choice.Value;
            if (string.Equals(
                    form.CurrentRunnerId,
                    targetRunnerId,
                    StringComparison.Ordinal))
            {
                return;
            }

            try
            {
                var updated = await _runnerAuthority.SetProfileRunnerAsync(
                    row.Game.Id,
                    row.Profile.Id,
                    form.CurrentRunnerId,
                    targetRunnerId ?? string.Empty,
                    ct).ConfigureAwait(false);
                if (updated is null)
                {
                    throw new SurfaceEditException(
                        "surface.item-not-found",
                        "The requested Rook game profile is no longer present; refresh the surface and try again.");
                }
            }
            catch (SurfaceEditException)
            {
                throw;
            }
            catch (InvalidOperationException)
            {
                throw new SurfaceEditException(
                    "surface.form-stale",
                    "The Rook profile changed since it was read; refresh the surface and try again.");
            }
            catch (Exception exception) when (exception is not OperationCanceledException
                and not OutOfMemoryException and not StackOverflowException)
            {
                throw new SurfaceEditException(
                    "surface.form-rejected",
                    "Choose the default runner or one of the installed Rook runners.");
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private SurfaceSection BuildToolsSection(
        IReadOnlyList<ManagedRunner> runners,
        RunnerCatalog? catalog,
        string? runnersRoot,
        IReadOnlyDictionary<string, int> usage)
    {
        var entries = catalog?.Entries ?? [];
        var rows = new List<(ManagedRunner Runner, RookRunnerIdentity.InstalledDescription Meta, int Order)>();
        foreach (var runner in runners)
        {
            var index = FindCatalogIndex(entries, runner.Id);
            var entry = index >= 0 ? entries[index] : null;
            rows.Add((runner, RookRunnerIdentity.DescribeInstalled(runner, entry), index >= 0 ? index : int.MaxValue));
        }

        var items = new List<SurfaceItem>(rows.Count);
        foreach (var row in rows
            .OrderBy(row => row.Meta.Provider, StringComparer.Ordinal)
            .ThenBy(row => row.Order)
            .ThenBy(row => row.Meta.Title, StringComparer.OrdinalIgnoreCase)
            .ThenBy(row => row.Runner.Id, StringComparer.Ordinal))
        {
            var runner = row.Runner;
            var meta = row.Meta;
            var title = SafeText(meta.Title, SafeText(runner.Id, "Runner", 256), 256);
            var rawVersion = SafeText(runner.Version, runner.Id, 128);
            var subtitle = $"Rook · {SafeText(runner.Kind, "runner", 32)} · {rawVersion}";
            var inUse = usage.TryGetValue(runner.Id, out var count) && count > 0;
            if (inUse)
            {
                subtitle += $" · in use by {count.ToString(CultureInfo.InvariantCulture)} "
                    + (count == 1 ? "game" : "games");
            }

            var architecture = SafePackageToken(meta.Architecture, "x86_64", 64);
            items.Add(new SurfaceItem(
                RookRunnerIdentity.ToolItemId(runner.Id),
                title,
                SafeText(subtitle, "Rook", 512))
            {
                Package = new SurfacePackage(
                    SafePackageToken(runner.Version, runner.Id, 128),
                    SafePackageToken(meta.Provider, "custom", 128),
                    SafePackageToken(meta.Channel, "stable", 64),
                    architecture,
                    Math.Max(0, runner.Bytes),
                    RookRunnerIdentity.ToolRevision(runner, runnersRoot),
                    ProtonArchitectures.IsCompatible(ProtonArchitectures.Host, meta.Architecture),
                    Installed: true)
                {
                    Target = PackageTarget,
                    ReleaseTag = meta.ReleaseTag,
                    UpdateFrom = null,
                    CanRemove = !inUse && RookRunnerIdentity.OwnsRoot(runner, runnersRoot),
                },
            });
        }

        return new SurfaceSection(ToolsSectionId, ToolsTitle, items);
    }

    private SurfaceSection BuildOffersSection(
        RunnerCatalog? catalog,
        bool catalogFailed,
        IReadOnlyList<ManagedRunner> runners,
        string? runnersRoot)
    {
        if (catalogFailed)
        {
            return new SurfaceSection(
                OffersSectionId,
                OffersTitle,
                [
                    new SurfaceItem(
                        "proton.rook.offers-unavailable",
                        "Runner offers unavailable",
                        "The Rook runner catalog could not be read."),
                ]);
        }

        if (catalog is null)
        {
            return new SurfaceSection(
                OffersSectionId,
                OffersTitle,
                [
                    new SurfaceItem(
                        "proton.rook.offers-unavailable",
                        "Runner offers unavailable",
                        "The Rook runner catalog could not be read."),
                ]);
        }

        var offers = RookRunnerIdentity.EligibleOffers(catalog);
        if (offers.Count == 0)
        {
            return new SurfaceSection(
                OffersSectionId,
                OffersTitle,
                [
                    new SurfaceItem(
                        "proton.rook.no-offers",
                        "No available runner builds",
                        "The Rook runner catalog has no supported builds."),
                ]);
        }

        var entries = catalog.Entries;
        var descriptions = new Dictionary<string, RookRunnerIdentity.OfferDescription>(StringComparer.Ordinal);
        var familyFirstIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var index = 0; index < entries.Count; index++)
        {
            var entry = entries[index];
            var metadata = RookRunnerIdentity.Describe(entry);
            var family = RookRunnerIdentity.FamilyKey(metadata, entry.Id);
            descriptions[entry.Id] = new RookRunnerIdentity.OfferDescription(metadata, family);
            if (!familyFirstIndex.ContainsKey(family))
                familyFirstIndex[family] = index;
        }

        var catalogIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var index = 0; index < entries.Count; index++)
        {
            if (!catalogIndex.ContainsKey(entries[index].Id))
                catalogIndex[entries[index].Id] = index;
        }

        var installedIds = new HashSet<string>(StringComparer.Ordinal);
        var installedByFamily = new Dictionary<string, List<(ManagedRunner Runner, int Order)>>(StringComparer.Ordinal);
        foreach (var runner in runners)
        {
            installedIds.Add(runner.Id);
            var index = FindCatalogIndex(entries, runner.Id);
            var entry = index >= 0 ? entries[index] : null;
            var metadata = RookRunnerIdentity.DescribeInstalled(runner, entry);
            var family = entry is not null && descriptions.TryGetValue(entry.Id, out var known)
                ? known.Family
                : RookRunnerIdentity.FamilyKey(metadata, runner.Id);
            if (!installedByFamily.TryGetValue(family, out var list))
            {
                list = [];
                installedByFamily[family] = list;
            }

            list.Add((runner, index >= 0 ? index : int.MaxValue));
        }

        var items = new List<SurfaceItem>(offers.Count);
        foreach (var offer in offers)
        {
            var entry = offer.Entry;
            var metadata = descriptions[entry.Id].Metadata;
            var family = descriptions[entry.Id].Family;
            var installed = installedIds.Contains(entry.Id);
            var compatible = ProtonArchitectures.IsCompatible(
                ProtonArchitectures.Host,
                metadata.Architecture);
            string? updateFrom = null;
            if (!installed
                && compatible
                && familyFirstIndex.TryGetValue(family, out var first)
                && first == catalogIndex.GetValueOrDefault(entry.Id, -1)
                && installedByFamily.TryGetValue(family, out var siblings))
            {
                var sibling = siblings
                    .Where(candidate => !string.Equals(
                        candidate.Runner.Id, entry.Id, StringComparison.Ordinal))
                    .OrderBy(candidate => candidate.Order)
                    .ThenByDescending(candidate => candidate.Runner.InstalledAt)
                    .ThenBy(candidate => candidate.Runner.Id, StringComparer.Ordinal)
                    .FirstOrDefault();
                if (sibling.Runner is not null
                    && !string.Equals(sibling.Runner.Version, entry.Version, StringComparison.Ordinal))
                {
                    updateFrom = SafeText(sibling.Runner.Version, sibling.Runner.Id, 128);
                }
            }

            var rawVersion = SafeText(entry.Version, entry.Id, 128);
            var providerLabel = SafeText(metadata.Provider, "custom", 64);
            var channelLabel = SafeText(metadata.Channel, "stable", 64);
            var architectureLabel = SafeText(metadata.Architecture, "x86_64", 64);
            var subtitle = new List<string>(6)
            {
                rawVersion,
                $"{providerLabel} {channelLabel}",
                architectureLabel,
                ByteSize(Math.Max(0, entry.Bytes)),
            };
            if (!compatible)
                subtitle.Add("incompatible with this host");
            if (installed)
                subtitle.Add("installed");
            if (updateFrom is not null)
                subtitle.Add($"updates {updateFrom}");

            items.Add(new SurfaceItem(
                offer.Id,
                SafeText(metadata.Title, entry.Id, 256),
                SafeText(string.Join(" · ", subtitle), entry.Id, 512))
            {
                Package = new SurfacePackage(
                    SafePackageToken(entry.Version, entry.Id, 128),
                    SafePackageToken(metadata.Provider, "custom", 128),
                    SafePackageToken(metadata.Channel, "stable", 64),
                    SafePackageToken(metadata.Architecture, "x86_64", 64),
                    Math.Max(0, entry.Bytes),
                    RookRunnerIdentity.OfferRevision(entry, runnersRoot),
                    compatible,
                    installed)
                {
                    Target = PackageTarget,
                    ReleaseTag = metadata.ReleaseTag,
                    UpdateFrom = updateFrom,
                    CanRemove = false,
                },
            });
        }

        return new SurfaceSection(OffersSectionId, OffersTitle, items);
    }

    private sealed record RookGameRow(
        string ItemId,
        LocalGame Game,
        LocalLaunchProfile Profile,
        string Title,
        string Subtitle,
        string? RelatedItemId,
        ProtonRookProfileForm.State? Form);

    private SurfaceSection BuildGamesSection(
        IReadOnlyList<LocalGame> recipes,
        IReadOnlyList<ManagedRunner> runners,
        RunnerCatalog? catalog)
    {
        var rows = ProjectGameRows(recipes, runners, catalog, TryRunnersRoot());
        var items = new List<SurfaceItem>(rows.Count);
        foreach (var row in rows)
        {
            items.Add(new SurfaceItem(
                row.ItemId,
                row.Title,
                row.Subtitle,
                string.IsNullOrWhiteSpace(row.Game.Id) ? null : row.Game.Id)
            {
                RelatedItemId = row.RelatedItemId,
                Form = row.Form?.Form,
            });
        }

        return new SurfaceSection(GamesSectionId, GamesTitle, items);
    }

    private IReadOnlyList<RookGameRow> ProjectGameRows(
        IReadOnlyList<LocalGame> recipes,
        IReadOnlyList<ManagedRunner> runners,
        RunnerCatalog? catalog,
        string? runnersRoot)
    {
        var entries = catalog?.Entries ?? [];
        var runnerTitles = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var runner in runners)
        {
            var index = FindCatalogIndex(entries, runner.Id);
            var entry = index >= 0 ? entries[index] : null;
            runnerTitles[runner.Id] = SafeText(
                RookRunnerIdentity.DescribeInstalled(runner, entry).Title,
                runner.Id,
                256);
        }

        var rows = new List<RookGameRow>();
        var usedIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var game in recipes)
        {
            if (rows.Count >= MaxGames)
                break;
            var profiles = game.ProfileList;
            if (profiles.Count == 0)
                continue;

            var gameTitle = SafeText(game.Name, SafeText(game.Id, "Game", 64), 256);
            foreach (var profile in profiles)
            {
                if (rows.Count >= MaxGames)
                    break;
                var requested = string.IsNullOrWhiteSpace(profile.RunnerId)
                    ? null
                    : profile.RunnerId.Trim();
                var runnerId = requested is not null && runnerTitles.ContainsKey(requested)
                    ? requested
                    : null;
                var toolTitle = runnerId is not null && runnerTitles.TryGetValue(runnerId, out var mapped)
                    ? mapped
                    : "Default";
                var subtitle = profiles.Count > 1
                    ? SafeText(profile.Name, "Default", 64) + " · " + toolTitle
                    : toolTitle;
                var baseId = RookRunnerIdentity.GameItemId(game.Id);
                var id = baseId;
                var suffix = 2;
                while (!usedIds.Add(id))
                    id = baseId + "-" + (suffix++).ToString(CultureInfo.InvariantCulture);
                var form = _runnerAuthority is null
                    ? null
                    : ProtonRookProfileForm.Create(
                        id,
                        game,
                        profile,
                        runners,
                        runnerTitles,
                        runnersRoot);
                rows.Add(new RookGameRow(
                    id,
                    game,
                    profile,
                    gameTitle,
                    SafeText(subtitle, "Default", 512),
                    runnerId is null ? null : RookRunnerIdentity.ToolItemId(runnerId),
                    form));
            }
        }

        return rows;
    }

    private string? TryRunnersRoot()
    {
        try
        {
            return ManagedRunnerPaths.Root(_options);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return null;
        }
    }

    private async Task<IReadOnlyList<ManagedRunner>> TryListRunnersAsync(CancellationToken ct)
    {
        try
        {
            return await _runners.ListAsync(ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return [];
        }
    }

    private async Task<IReadOnlyList<LocalGame>> TryListRecipesAsync(CancellationToken ct)
    {
        try
        {
            return await _repository.ListAsync(ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return [];
        }
    }

    private RunnerCatalog? TryLoadCatalog(out bool failed)
    {
        try
        {
            failed = false;
            return RunnerCatalogLoader.Load(_options);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            failed = true;
            return null;
        }
    }

    private static int FindCatalogIndex(
        IReadOnlyList<RunnerCatalogEntry> entries,
        string runnerId)
    {
        for (var index = 0; index < entries.Count; index++)
        {
            if (string.Equals(entries[index].Id, runnerId, StringComparison.Ordinal))
                return index;
        }

        return -1;
    }

    private static Dictionary<string, int> CountUsage(IReadOnlyList<LocalGame> recipes)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var game in recipes)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var profile in game.ProfileList)
            {
                if (string.IsNullOrWhiteSpace(profile.RunnerId))
                    continue;
                seen.Add(profile.RunnerId.Trim());
            }

            foreach (var runnerId in seen)
                counts[runnerId] = counts.GetValueOrDefault(runnerId) + 1;
        }

        return counts;
    }

    private static void TryRemove(ManagedRunner runner, string runnersRoot)
    {
        try
        {
            ManagedRunnerInstaller.Remove(runner, runnersRoot);
        }
        catch (ManagedRunnerException)
        {
            // Cleanup is best effort; the original failure is the useful diagnostic.
        }
    }

    private static SurfaceEditException MapInstallError(
        ManagedRunnerException exception,
        string title)
    {
        var message = exception.Code switch
        {
            ManagedRunnerErrors.DownloadFailed => $"Could not download '{title}'.",
            ManagedRunnerErrors.ChecksumMismatch => $"'{title}' failed checksum verification.",
            ManagedRunnerErrors.ArchiveInvalid => $"The archive for '{title}' is invalid or unsupported.",
            ManagedRunnerErrors.ExecutableMissing =>
                $"The archive for '{title}' does not contain a supported runner executable.",
            ManagedRunnerErrors.Duplicate =>
                $"A runner directory for '{title}' already exists; this action never replaces a runner.",
            ManagedRunnerErrors.Invalid => $"The catalog data for '{title}' is invalid.",
            _ => $"Could not install '{title}'.",
        };
        return new SurfaceEditException("surface.install-rejected", message);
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
        var token = builder.ToString();
        while (token.Contains("..", StringComparison.Ordinal))
            token = token.Replace("..", ".", StringComparison.Ordinal);
        token = token.TrimEnd(':', '.');
        return token.Length == 0 ? "value" : token;
    }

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

/// <summary>Stable identity, display mapping and revision rules for Rook runner offers and
/// installed records. Revisions are opaque SHA-512 tokens over the live inputs and destination
/// scope; no path or URL reaches the rendered surface.</summary>
internal static class RookRunnerIdentity
{
    internal const string ToolPrefix = "proton.rook.tool.";
    internal const string OfferPrefix = "proton.rook.offer.";
    internal const string GamePrefix = "proton.rook.game.";

    internal sealed record OfferDescription(
        RookRunnerMetadata Metadata,
        string Family);

    internal sealed record InstalledDescription(
        string Provider,
        string Variant,
        string Channel,
        string Architecture,
        string Title,
        string? ReleaseTag);

    internal sealed record RookRunnerMetadata(
        string Provider,
        string Variant,
        string Channel,
        string Architecture,
        string Title,
        string? ReleaseTag);

    internal sealed record OfferItem(RunnerCatalogEntry Entry, string Id);

    internal static string ToolItemId(string runnerId) =>
        ToolPrefix + ItemToken(runnerId, "runner");

    internal static string OfferItemId(string entryId) =>
        OfferPrefix + ItemToken(entryId, "offer");

    internal static string GameItemId(string gameId) =>
        GamePrefix + ItemToken(gameId, "game");

    internal static bool IsValidRevision(string? revision) =>
        revision is { Length: 128 }
        && revision.All(character =>
            character is >= 'a' and <= 'f' or >= '0' and <= '9');

    internal static IReadOnlyList<OfferItem> EligibleOffers(RunnerCatalog catalog)
    {
        var offers = new List<OfferItem>(catalog.Entries.Count);
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in catalog.Entries)
        {
            if (string.Equals(Describe(entry).Provider, "luxtorpeda", StringComparison.Ordinal))
                continue;
            var baseId = OfferItemId(entry.Id);
            var id = baseId;
            var suffix = 2;
            while (!used.Add(id))
                id = baseId + "-" + (suffix++).ToString(CultureInfo.InvariantCulture);
            offers.Add(new OfferItem(entry, id));
        }

        return offers;
    }

    internal static RookRunnerMetadata Describe(RunnerCatalogEntry entry)
    {
        var provider = ProviderFor(entry.Url, entry.Id);
        var variant = VariantFor(provider, entry.Id, entry.Version, entry.Url);
        var channel = ChannelFor(entry.Id, entry.Version, entry.Url);
        var title = TitleFor(provider, variant, entry.Version, entry.Id);
        return new RookRunnerMetadata(
            provider,
            variant,
            channel,
            ProtonArchitectures.X86_64,
            title,
            ReleaseTag: ProtonReleaseTag.FromUrl(entry.Url));
    }

    internal static InstalledDescription DescribeInstalled(
        ManagedRunner runner,
        RunnerCatalogEntry? entry)
    {
        var catalog = entry is null ? null : Describe(entry);
        var provider = catalog?.Provider ?? ProviderFor(runner.SourceUrl, runner.Id);
        var variant = catalog?.Variant
            ?? VariantFor(provider, runner.Id, runner.Version, runner.SourceUrl);
        var channel = catalog?.Channel
            ?? ChannelFor(runner.Id, runner.Version, runner.SourceUrl);
        var version = string.IsNullOrWhiteSpace(runner.Version)
            ? entry?.Version ?? runner.Id
            : runner.Version;
        var title = TitleFor(provider, variant, version, runner.Id);
        var releaseTag = ProtonReleaseTag.FromUrl(runner.SourceUrl)
            ?? (entry is not null
                && string.Equals(entry.Version, version, StringComparison.Ordinal)
                    ? catalog?.ReleaseTag
                    : null);
        return new InstalledDescription(
            provider,
            variant,
            channel,
            ProtonArchitectures.X86_64,
            title,
            releaseTag);
    }

    internal static string FamilyKey(RookRunnerMetadata metadata, string id) =>
        metadata.Provider == "custom"
            ? $"custom|{id}"
            : $"{metadata.Provider}|{metadata.Variant}|{metadata.Channel}";

    internal static string FamilyKey(InstalledDescription metadata, string id) =>
        metadata.Provider == "custom"
            ? $"custom|{id}"
            : $"{metadata.Provider}|{metadata.Variant}|{metadata.Channel}";

    internal static string OfferRevision(RunnerCatalogEntry entry, string? runnersRoot)
    {
        var builder = new StringBuilder(384);
        Append(builder, "rook-runner-offer-v1");
        Append(builder, entry.Id);
        Append(builder, entry.Kind);
        Append(builder, entry.Version);
        Append(builder, entry.Url);
        Append(builder, entry.Hash);
        Append(builder, entry.HashAlgorithm);
        Append(builder, entry.Bytes.ToString(CultureInfo.InvariantCulture));
        Append(builder, DestinationScope(runnersRoot));
        return Digest(builder);
    }

    internal static string ToolRevision(ManagedRunner runner, string? runnersRoot)
    {
        var builder = new StringBuilder(512);
        Append(builder, "rook-runner-installed-v1");
        Append(builder, runner.Id);
        Append(builder, runner.Kind);
        Append(builder, runner.Version);
        Append(builder, runner.Root);
        Append(builder, runner.Executable);
        Append(builder, runner.SourceUrl);
        Append(builder, runner.Hash);
        Append(builder, runner.HashAlgorithm);
        Append(builder, runner.Bytes.ToString(CultureInfo.InvariantCulture));
        Append(builder, runner.InstalledAt.ToString("O", CultureInfo.InvariantCulture));
        Append(builder, DestinationScope(runnersRoot));
        return Digest(builder);
    }

    internal static bool OwnsRoot(ManagedRunner runner, string? runnersRoot)
    {
        if (string.IsNullOrWhiteSpace(runner.Root) || string.IsNullOrWhiteSpace(runnersRoot))
            return false;
        try
        {
            var root = Path.GetFullPath(runner.Root);
            var managed = Path.TrimEndingDirectorySeparator(Path.GetFullPath(runnersRoot))
                + Path.DirectorySeparatorChar;
            return root.StartsWith(managed, StringComparison.Ordinal);
        }
        catch (Exception exception) when (exception is
            ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    internal static string ProviderFor(string? url, string id)
    {
        var fromUrl = ProviderFromUrl(url);
        return fromUrl == "custom" ? ProviderFromId(id) : fromUrl;
    }

    private static string ProviderFromUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)
            || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return "custom";
        }

        var host = uri.Host.ToLowerInvariant();
        var path = uri.AbsolutePath.ToLowerInvariant();
        if (host == "github.com")
        {
            if (path.StartsWith("/kron4ek/wine-builds", StringComparison.Ordinal))
                return "wine";
            if (path.StartsWith("/gloriouseggroll/proton-ge-custom", StringComparison.Ordinal))
                return "proton-ge";
            if (path.StartsWith("/cachyos/proton-cachyos", StringComparison.Ordinal))
                return "proton-cachyos";
            if (path.StartsWith("/dawn-winery/dwproton-mirror", StringComparison.Ordinal))
                return "dw-proton";
            if (path.StartsWith("/nanomatters/proton-salkim", StringComparison.Ordinal))
                return "proton-wineland";
            if (path.StartsWith("/spookyskeletons/proton-rtsp", StringComparison.Ordinal))
                return "proton-rtsp";
            if (path.StartsWith("/bananaworks07/proton", StringComparison.Ordinal))
                return "proton-em";
        }
        else if (host == "codeberg.org"
            && path.StartsWith("/luxtorpeda/luxtorpeda", StringComparison.Ordinal))
        {
            return "luxtorpeda";
        }

        return "custom";
    }

    private static string ProviderFromId(string? id)
    {
        var value = (id ?? string.Empty).ToLowerInvariant();
        if (value.StartsWith("wine-", StringComparison.Ordinal))
            return "wine";
        if (value.StartsWith("proton-ge-", StringComparison.Ordinal))
            return "proton-ge";
        if (value.StartsWith("proton-cachyos-", StringComparison.Ordinal))
            return "proton-cachyos";
        if (value.StartsWith("dw-proton-", StringComparison.Ordinal))
            return "dw-proton";
        if (value.StartsWith("proton-wineland-", StringComparison.Ordinal))
            return "proton-wineland";
        if (value.StartsWith("proton-rtsp-", StringComparison.Ordinal))
            return "proton-rtsp";
        if (value.StartsWith("luxtorpeda-", StringComparison.Ordinal))
            return "luxtorpeda";
        if (value.StartsWith("proton-em-", StringComparison.Ordinal))
            return "proton-em";
        return "custom";
    }

    private static string VariantFor(
        string provider,
        string id,
        string? version,
        string? url)
    {
        if (provider != "wine")
            return provider;
        var haystack = string.Join(
            ' ',
            id,
            version ?? string.Empty,
            url ?? string.Empty).ToLowerInvariant();
        if (haystack.Contains("staging-tkg", StringComparison.Ordinal)
            || haystack.Contains("staging_tkg", StringComparison.Ordinal))
        {
            return "staging-tkg";
        }

        if (haystack.Contains("staging", StringComparison.Ordinal))
            return "staging";
        if (haystack.Contains("vanilla", StringComparison.Ordinal))
            return "vanilla";
        if (haystack.Contains("proton", StringComparison.Ordinal))
            return "proton";
        return "wine";
    }

    private static string ChannelFor(string id, string? version, string? url)
    {
        var haystack = string.Join(
            ' ',
            id,
            version ?? string.Empty,
            url ?? string.Empty).ToLowerInvariant();
        if (haystack.Contains("nightly", StringComparison.Ordinal)
            || haystack.Contains("preview", StringComparison.Ordinal)
            || haystack.Contains("canary", StringComparison.Ordinal)
            || haystack.Contains("alpha", StringComparison.Ordinal)
            || haystack.Contains("beta", StringComparison.Ordinal)
            || haystack.Contains("-rc", StringComparison.Ordinal)
            || haystack.Contains(".rc", StringComparison.Ordinal))
        {
            return "preview";
        }

        return haystack.Contains("legacy", StringComparison.Ordinal) ? "legacy" : "stable";
    }

    private static string TitleFor(
        string provider,
        string variant,
        string? version,
        string id)
    {
        var safeVersion = CleanDisplay(version);
        var safeId = CleanDisplay(id);
        return provider switch
        {
            "wine" => WineTitle(variant, safeVersion),
            "proton-ge" => GeTitle(safeVersion),
            "proton-cachyos" => PrefixVersion("Proton-CachyOS", safeVersion),
            "dw-proton" => PrefixVersion("DW-Proton", safeVersion),
            "proton-wineland" => PrefixVersion("Proton-Wineland", safeVersion),
            "proton-rtsp" => PrefixVersion("Proton-RTSP", safeVersion),
            "luxtorpeda" => PrefixVersion("Luxtorpeda", safeVersion),
            "proton-em" => PrefixVersion("Proton-EM", StripPrefix(safeVersion, "EM-")),
            _ => safeId.Length == 0 ? "Runner" : safeId,
        };
    }

    private static string WineTitle(string variant, string version)
    {
        var label = variant switch
        {
            "proton" => "Wine Proton",
            "staging" => "Wine Staging",
            "staging-tkg" => "Wine Staging TkG",
            "vanilla" => "Wine Vanilla",
            _ => "Wine",
        };
        return version.Length == 0 ? label : $"{label} {version}";
    }

    private static string GeTitle(string version)
    {
        if (version.Length == 0)
            return "GE-Proton";
        var rest = version.StartsWith("GE-Proton", StringComparison.OrdinalIgnoreCase)
            ? version["GE-Proton".Length..].TrimStart(' ', '-')
            : version;
        return rest.Length == 0 ? "GE-Proton" : $"GE-Proton {rest}";
    }

    private static string PrefixVersion(string label, string version)
    {
        if (version.Length == 0)
            return label;
        return version.StartsWith(label, StringComparison.OrdinalIgnoreCase)
            ? label + version[label.Length..]
            : $"{label} {version}";
    }

    private static string StripPrefix(string value, string prefix) =>
        value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? value[prefix.Length..].TrimStart()
            : value;

    private static string CleanDisplay(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;
        var cleaned = value.Any(char.IsControl)
            ? new string(value.Where(character => !char.IsControl(character)).ToArray()).Trim()
            : value.Trim();
        return cleaned.Replace('/', '-').Replace('\\', '-');
    }

    private static string ItemToken(string? value, string fallback)
    {
        if (string.IsNullOrWhiteSpace(value))
            return fallback;
        var builder = new StringBuilder(Math.Min(value.Length, 64));
        foreach (var character in value.Trim())
        {
            if (builder.Length >= 64)
                break;
            if (char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.' or ':')
                builder.Append(character);
            else
                builder.Append('-');
        }

        var token = builder.ToString();
        while (token.Contains("..", StringComparison.Ordinal))
            token = token.Replace("..", ".", StringComparison.Ordinal);
        token = token.Trim('-', ':', '.');
        if (token.Length == 0)
            return fallback;
        return char.IsAsciiLetterOrDigit(token[0]) ? token : "r" + token;
    }

    private static string Digest(StringBuilder builder) =>
        Convert.ToHexString(SHA512.HashData(Encoding.UTF8.GetBytes(builder.ToString())))
            .ToLowerInvariant();

    private static string DestinationScope(string? runnersRoot)
    {
        if (string.IsNullOrWhiteSpace(runnersRoot))
            return string.Empty;
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(runnersRoot));
        }
        catch (Exception exception) when (exception is ArgumentException
            or NotSupportedException
            or PathTooLongException)
        {
            return runnersRoot.Trim();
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

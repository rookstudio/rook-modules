using System.Globalization;
using Re.GameFamilies.Content;
using Re.GameFamilies.Loaders;
using Re.Product;

namespace Re.Module.Recipes;

/// <summary>The platform-facing projection of one recipe pack. It maps the pack's active
/// package-source profile onto <see cref="IContentGame"/>, <see cref="IContentEdit"/>,
/// <see cref="IContentApply"/> and <see cref="IContentUpdate"/>, and exposes the pack's local
/// launcher layout to backup and its Steam screenshot folder to captures. Reads use the same
/// profile primitives as the commands; no surface invents a game fact.</summary>
internal static class RecipeContent
{
    private static readonly ContentPolicy Policy = new(
        Install: ContentVersionPolicies.LatestCompatible,
        Pack: ContentVersionPolicies.Exact,
        ResolveDependencies: true,
        CheckUpdates: true);

    private static readonly string[] ScreenshotExtensions = [".png", ".jpg", ".jpeg"];

    /// <summary>Content entries for the active profile, excluding the loader package. The platform
    /// sees stable <c>&lt;source&gt;:Namespace/Name</c> ids; no path or family fact leaks into the
    /// neutral profile.</summary>
    public static Task<IReadOnlyList<ContentProfile>> ListProfilesAsync(
        RecipeRuntime runtime,
        GamePack pack,
        string? failure,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(pack);
        ct.ThrowIfCancellationRequested();
        if (failure is not null)
            return Task.FromResult<IReadOnlyList<ContentProfile>>([]);
        try
        {
            return Task.FromResult<IReadOnlyList<ContentProfile>>([Profile(runtime, pack)]);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return Task.FromResult<IReadOnlyList<ContentProfile>>(
            [
                Empty(runtime, pack, $"The profile could not be read: {exception.Message}"),
            ]);
        }
    }

    /// <summary>Searches the pack's package source. The platform page is a view over the provider's one bounded
    /// page; no instance is required because the query does not resolve a game version.</summary>
    public static async Task<IReadOnlyList<ContentPackage>> SearchAsync(
        RecipeRuntime runtime,
        GamePack pack,
        ContentQuery query,
        string? failure,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(pack);
        ArgumentNullException.ThrowIfNull(query);
        ct.ThrowIfCancellationRequested();
        if (failure is not null)
            return [];
        ValidateInstance(query.InstanceId);
        var descriptor = RequireDescriptor(runtime, pack);
        if (!string.IsNullOrWhiteSpace(query.Source)
            && !string.Equals(query.Source, descriptor.Kind, StringComparison.OrdinalIgnoreCase))
        {
            throw new ContentCapabilityException(
                ContentErrorCodes.Unresolvable,
                $"Unknown content source '{query.Source}' for pack '{pack.Id}'.");
        }
        if (query.Kind is { } kind
            && !string.Equals(kind, ContentKinds.Mod, StringComparison.OrdinalIgnoreCase))
        {
            return [];
        }

        var limit = Math.Clamp(query.Limit, 1, 100);
        var page = Math.Max(1, query.Page);
        var requested = (int)Math.Min(100L, (long)limit * page);
        var rows = await new RecipePackageService(runtime)
            .SearchAsync(pack, query.Query ?? string.Empty, requested, ct)
            .ConfigureAwait(false);
        return rows
            .Skip((page - 1) * limit)
            .Take(limit)
            .Select(row => new ContentPackage(
                $"{descriptor.PackageIdPrefix}{row.Namespace}/{row.Name}",
                row.FullName,
                ContentKinds.Mod,
                Source: descriptor.Kind,
                Summary: row.Description)
            {
                Facts = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["namespace"] = row.Namespace,
                    ["name"] = row.Name,
                    ["fullName"] = row.FullName,
                    ["downloads"] = row.Downloads.ToString(CultureInfo.InvariantCulture),
                    ["updated"] = row.Updated?.ToString("O", CultureInfo.InvariantCulture)
                        ?? string.Empty,
                    ["deprecated"] = row.Deprecated ? "true" : "false",
                },
            })
            .ToArray();
    }

    /// <summary>Resolves the requested selectors and their required dependencies into exact
    /// packages without writing. An empty selection answers with the current profile so a surface
    /// can preview an update.</summary>
    public static async Task<ContentResolution> ResolveAsync(
        RecipeRuntime runtime,
        GamePack pack,
        ContentPlanRequest request,
        string? failure,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(pack);
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();
        if (failure is not null)
        {
            return new ContentResolution(false, [])
            {
                Conflicts = [new ContentConflict(pack.EcosystemId, "unreadable", failure)],
            };
        }
        ValidateInstance(request.InstanceId);
        if (request.Selections.Count == 0)
            return new ContentResolution(true, CurrentPackages(runtime, pack));

        var resolution = await new RecipePackageService(runtime)
            .ResolveAsync(pack, request.Selections, request.Policy, ct)
            .ConfigureAwait(false);
        return resolution.Resolution;
    }

    /// <summary>Installs the exact closure after the platform's confirmation and network grant.
    /// It writes into the active profile, creating the default profile only after consent.</summary>
    public static async Task<ContentApplyResult> ApplyAsync(
        RecipeRuntime runtime,
        GamePack pack,
        ContentApplyRequest request,
        IProgress<ContentApplyProgress>? progress,
        string? failure,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(pack);
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();
        if (failure is not null)
            throw new ContentCapabilityException(ContentErrorCodes.Unresolvable, failure);
        if (!request.Confirmed)
        {
            throw new ContentCapabilityException(
                ContentErrorCodes.ConsentRequired,
                "Installing recipe content writes the profile; re-run with --yes.");
        }
        if (!request.AllowDownload)
        {
            throw new ContentCapabilityException(
                ContentErrorCodes.DownloadNotAllowed,
                "Installing recipe content downloads package archives; re-run with "
                + "--allow-download.");
        }
        ValidateInstance(request.InstanceId);
        if (runtime.EffectfulRefusal(pack) is { } refusal)
            throw new ContentCapabilityException(ContentErrorCodes.Unresolvable, refusal);
        if (request.Selections.Count == 0)
        {
            return new ContentApplyResult(
                false,
                CurrentPackages(runtime, pack),
                ["No selections were named; the active profile was not changed."]);
        }

        progress?.Report(new ContentApplyProgress(ContentApplyStages.Resolve));
        var resolution = await new RecipePackageService(runtime)
            .ResolveAsync(pack, request.Selections, request.Policy, ct)
            .ConfigureAwait(false);
        if (!resolution.Resolution.CanApply)
            throw new ContentCapabilityException(
                ContentErrorCodes.Unresolvable,
                resolution.Resolution.Conflicts.FirstOrDefault()?.Message
                ?? "The requested content closure has a conflict.");
        if (resolution.Pins.Count == 0)
            throw new ContentCapabilityException(
                ContentErrorCodes.Unresolvable,
                "The request resolved only the loader package; there is nothing to install.");

        var total = resolution.Pins.Count;
        progress?.Report(new ContentApplyProgress(ContentApplyStages.Download, 0, total));
        var context = runtime.InspectContext(pack, ct);
        var profileName = context.Profiles.ActiveName ?? context.Profiles.EnsureDefaultActive();
        var change = await new RecipePackageService(runtime)
            .ApplyExactAsync(pack, profileName, resolution.Pins, replace: false, ct)
            .ConfigureAwait(false);
        if (!change.Succeeded)
        {
            throw new ContentCapabilityException(
                ContentErrorCodes.Unresolvable,
                change.Detail);
        }
        progress?.Report(new ContentApplyProgress(ContentApplyStages.Write, total, total));
        progress?.Report(new ContentApplyProgress(ContentApplyStages.Verify, total, total));
        progress?.Report(new ContentApplyProgress(
            ContentApplyStages.Complete, total, total, 1));
        return new ContentApplyResult(
            true,
            resolution.Resolution.Packages,
            change.Warnings);
    }

    /// <summary>Toggles installed package ids in the active profile.</summary>
    public static async Task<ContentProfile> SetEnabledAsync(
        RecipeRuntime runtime,
        GamePack pack,
        ContentToggleRequest request,
        string? failure,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(pack);
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();
        if (failure is not null)
            throw new ContentCapabilityException(ContentErrorCodes.Unresolvable, failure);
        if (!request.Confirmed)
        {
            throw new ContentCapabilityException(
                ContentErrorCodes.ConsentRequired,
                "Changing enabled recipe content writes the profile; re-run with --yes.");
        }
        ValidateInstance(request.InstanceId);
        if (runtime.EffectfulRefusal(pack) is { } refusal)
            throw new ContentCapabilityException(ContentErrorCodes.Unresolvable, refusal);
        if (request.EntryIds.Count == 0)
        {
            throw new ContentCapabilityException(
                ContentErrorCodes.InvalidPackage,
                $"Add at least one {RequireDescriptor(runtime, pack).PackageIdPrefix}"
                + "Namespace/Name entry id.");
        }

        var tokens = request.EntryIds
            .Select(id => EntryToken(runtime, pack, id))
            .ToArray();
        var change = await new RecipePackageService(runtime)
            .SetEnabledAsync(pack, tokens, request.Enabled, force: false, ct)
            .ConfigureAwait(false);
        if (!change.Succeeded)
        {
            throw new ContentCapabilityException(
                MapCode(change.Code),
                change.Detail);
        }
        return Profile(runtime, pack);
    }

    /// <summary>Replaces the active profile's load order after the loader family declares that it
    /// consumes one. The order must name every enabled package exactly once.</summary>
    public static Task<ContentProfile> ReorderAsync(
        RecipeRuntime runtime,
        GamePack pack,
        ContentOrderRequest request,
        string? failure,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(pack);
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();
        if (failure is not null)
            throw new ContentCapabilityException(ContentErrorCodes.Unresolvable, failure);
        if (!request.Confirmed)
        {
            throw new ContentCapabilityException(
                ContentErrorCodes.ConsentRequired,
                "Changing the recipe load order writes the profile; re-run with --yes.");
        }
        ValidateInstance(request.InstanceId);
        if (runtime.EffectfulRefusal(pack) is { } refusal)
            throw new ContentCapabilityException(ContentErrorCodes.Unresolvable, refusal);
        var family = runtime.LoaderFamily(pack)
            ?? throw new ContentCapabilityException(
                ContentErrorCodes.EditUnsupported,
                $"Pack '{pack.Id}' has no loader-family provider.");
        if (!family.SupportsLoadOrder)
        {
            throw new ContentCapabilityException(
                ContentErrorCodes.EditUnsupported,
                $"{family.Label} does not consume an explicit load order.");
        }
        var (_, profiles) = ReadContext(runtime, pack);
        var profileName = profiles.ActiveName
            ?? throw new ContentCapabilityException(
                ContentErrorCodes.NoInstance,
                "No profile is active; create or select one first.");
        var tokens = request.EntryIds
            .Select(id => EntryToken(runtime, pack, id))
            .ToArray();
        try
        {
            _ = profiles.SetLoadOrder(tokens);
        }
        catch (Exception exception) when (exception is IOException
            or InvalidDataException
            or InvalidOperationException
            or FileNotFoundException)
        {
            throw new ContentCapabilityException(ContentErrorCodes.InvalidPackage, exception.Message);
        }
        return Task.FromResult(Profile(runtime, pack));
    }

    /// <summary>Computes a deterministic dependency-first order for the active profile. It is a
    /// stable sort over the family's order, not a game-specific masterlist; a cycle is refused.</summary>
    public static Task<ContentProfile> SortAsync(
        RecipeRuntime runtime,
        GamePack pack,
        ContentSortRequest request,
        string? failure,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(pack);
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();
        if (failure is not null)
            throw new ContentCapabilityException(ContentErrorCodes.Unresolvable, failure);
        if (!request.Confirmed)
        {
            throw new ContentCapabilityException(
                ContentErrorCodes.ConsentRequired,
                "Sorting the recipe load order writes the profile; re-run with --yes.");
        }
        ValidateInstance(request.InstanceId);
        if (runtime.EffectfulRefusal(pack) is { } refusal)
            throw new ContentCapabilityException(ContentErrorCodes.Unresolvable, refusal);
        var family = runtime.LoaderFamily(pack)
            ?? throw new ContentCapabilityException(
                ContentErrorCodes.EditUnsupported,
                $"Pack '{pack.Id}' has no loader-family provider.");
        if (!family.SupportsLoadOrder)
        {
            throw new ContentCapabilityException(
                ContentErrorCodes.EditUnsupported,
                $"{family.Label} does not consume an explicit load order.");
        }
        var (_, profiles) = ReadContext(runtime, pack);
        var profileName = profiles.ActiveName
            ?? throw new ContentCapabilityException(
                ContentErrorCodes.NoInstance,
                "No profile is active; create or select one first.");
        var document = profiles.Read(profileName);
        var enabled = document.Packages
            .Where(package => package.Enabled)
            .ToDictionary(package => package.Key, StringComparer.OrdinalIgnoreCase);
        var preferred = ProfileOrder.Effective(document);
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var order = new List<string>(enabled.Count);
        void Visit(string key)
        {
            if (visited.Contains(key))
                return;
            if (!visiting.Add(key))
            {
                throw new ContentCapabilityException(
                    ContentErrorCodes.InvalidPackage,
                    $"The active profile has a dependency cycle at '{key}'.");
            }
            if (enabled.TryGetValue(key, out var package))
            {
                foreach (var text in package.Dependencies)
                {
                    var dependency = PackageDependency.Parse(text);
                    if (dependency.Key is { } dependencyKey && enabled.ContainsKey(dependencyKey))
                        Visit(dependencyKey);
                }
            }
            visiting.Remove(key);
            visited.Add(key);
            order.Add(key);
        }
        foreach (var key in preferred)
            Visit(key);
        try
        {
            _ = profiles.SetLoadOrder(order);
        }
        catch (Exception exception) when (exception is IOException
            or InvalidDataException
            or InvalidOperationException
            or FileNotFoundException)
        {
            throw new ContentCapabilityException(ContentErrorCodes.InvalidPackage, exception.Message);
        }
        return Task.FromResult(Profile(runtime, pack));
    }

    /// <summary>Reads the active profile against the provider without touching the loader or
    /// writing a recovery file.</summary>
    public static async Task<ContentUpdateCheck> CheckUpdateAsync(
        RecipeRuntime runtime,
        GamePack pack,
        string? instanceId,
        string? failure,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(pack);
        ValidateUpdateInstance(instanceId, pack);
        if (failure is not null)
            throw new ContentUpdateException(ContentUpdateErrorCodes.CheckFailed, failure);
        try
        {
            var (_, profiles) = ReadContext(runtime, pack);
            var profileName = profiles.ActiveName;
            if (profileName is null)
            {
                return new ContentUpdateCheck(
                    pack.EcosystemId,
                    ContentInstanceIds.Single,
                    null,
                    null,
                    false,
                    "No profile is active, so there is no managed content to update.",
                    []);
            }
            var document = profiles.Read(profileName);
            var rows = await new RecipePackageService(runtime)
                .OutdatedAsync(pack, document, ct)
                .ConfigureAwait(false);
            var changes = rows
                .Select(row => $"{row.Namespace}/{row.Name} {row.Installed} -> {row.Latest}")
                .ToArray();
            return new ContentUpdateCheck(
                pack.EcosystemId,
                ContentInstanceIds.Single,
                null,
                null,
                rows.Count > 0,
                rows.Count == 0
                    ? "Every package is current."
                    : $"{rows.Count} package(s) can update.",
                changes);
        }
        catch (ContentUpdateException)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            throw new ContentUpdateException(
                ContentUpdateErrorCodes.CheckFailed,
                exception.Message);
        }
    }

    /// <summary>Applies the active profile's outdated packages through the same resolver and
    /// journaled apply the update command uses. New required dependencies are installed in the
    /// same transaction.</summary>
    public static async Task<ContentUpdateResult> ApplyUpdateAsync(
        RecipeRuntime runtime,
        GamePack pack,
        ContentUpdateApplyRequest request,
        IProgress<ContentUpdateProgress>? progress,
        string? failure,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(pack);
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();
        if (!string.Equals(request.GameId, pack.EcosystemId, StringComparison.Ordinal))
        {
            throw new ContentUpdateException(
                ContentUpdateErrorCodes.ApplyFailed,
                $"The update request names '{request.GameId}', not '{pack.EcosystemId}'.");
        }
        if (!request.Confirmed)
        {
            throw new ContentUpdateException(
                ContentUpdateErrorCodes.ConfirmationRequired,
                "Updating recipe content writes the profile; re-run with --yes.");
        }
        ValidateUpdateInstance(request.InstanceId, pack);
        if (failure is not null)
            throw new ContentUpdateException(ContentUpdateErrorCodes.ApplyFailed, failure);
        if (runtime.EffectfulRefusal(pack) is { } refusal)
            throw new ContentUpdateException(ContentUpdateErrorCodes.ApplyFailed, refusal);

        progress?.Report(new ContentUpdateProgress("update"));
        var change = await new RecipePackageService(runtime)
            .UpdateAsync(pack, [], all: true, ct)
            .ConfigureAwait(false);
        if (!change.Succeeded)
        {
            throw new ContentUpdateException(
                ContentUpdateErrorCodes.ApplyFailed,
                change.Detail);
        }
        progress?.Report(new ContentUpdateProgress(
            "complete", 1, change.Packages.Count, change.Packages.Count));
        return new ContentUpdateResult(
            pack.EcosystemId,
            ContentInstanceIds.Single,
            change.Packages.Count > 0,
            null,
            null,
            change.Packages.Count,
            change.Detail,
            change.Packages);
    }

    /// <summary>One local backup set per pack. The launcher layout owns the profiles, loader
    /// manifest and active marker; the Steam install is external and is never claimed here.</summary>
    public static IReadOnlyList<BackupSet> BackupSets(
        RecipeRuntime runtime,
        GamePack pack,
        string? failure,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(pack);
        ct.ThrowIfCancellationRequested();
        if (failure is not null)
            return [];
        var root = runtime.LayoutRoot(pack);
        if (!Directory.Exists(root))
            return [];
        return
        [
            new BackupSet(
                ContentInstanceIds.Single,
                pack.DisplayName,
                root,
                [new BackupItem(root, BackupContentClass.LocalContent)])
            {
                RestoreHint = $"rl recipe status {pack.Id}",
            },
        ];
    }

    /// <summary>Every backup item in a recipe set is bundled local data, so the platform has
    /// already completed the restore; there is no remote byte to re-fetch.</summary>
    public static BackupRestoreResult Restore(BackupRestoreContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var restored = context.Sets
            .SelectMany(set => set.Items)
            .Count(item => item.Bundled);
        return new BackupRestoreResult(restored, 0, [], []);
    }

    /// <summary>Steam writes screenshots under <c>userdata/&lt;account&gt;/760/remote/&lt;app&gt;
    /// /screenshots</c>. The pack owns the app id; the path is a Steam platform fact, not a
    /// per-game guess.</summary>
    public static IReadOnlyList<CaptureRoot> CaptureRoots(
        RecipeRuntime runtime,
        GamePack pack,
        string? instanceId,
        string? failure,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(pack);
        ct.ThrowIfCancellationRequested();
        ValidateCaptureInstance(instanceId);
        if (failure is not null || pack.Game.Stores.Count == 0)
            return [];
        var steam = runtime.Discover(pack);
        return steam is null ? [] : RootsFor(steam.Root, pack.Game.Stores[0].AppId);
    }

    /// <summary>The pure Steam screenshot layout, shared by the runtime and tests.</summary>
    internal static IReadOnlyList<CaptureRoot> RootsFor(string steamRoot, uint appId)
    {
        if (appId == 0 || string.IsNullOrWhiteSpace(steamRoot))
            return [];
        var userdata = Path.Combine(steamRoot, "userdata");
        if (!Directory.Exists(userdata))
            return [];
        IReadOnlyList<string> accounts;
        try
        {
            accounts = Directory.EnumerateDirectories(userdata)
                .OrderBy(path => path, StringComparer.Ordinal)
                .ToArray();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return [];
        }

        var roots = new List<CaptureRoot>();
        foreach (var account in accounts)
        {
            var path = Path.Combine(
                account,
                "760",
                "remote",
                appId.ToString(CultureInfo.InvariantCulture),
                "screenshots");
            if (!Directory.Exists(path))
                continue;
            var index = roots.Count + 1;
            roots.Add(new CaptureRoot(
                index == 1
                    ? "screenshots"
                    : "screenshots-" + index.ToString(CultureInfo.InvariantCulture),
                ContentInstanceIds.Single,
                path,
                ScreenshotExtensions,
                "Steam screenshots"));
        }
        return roots;
    }

    internal static ContentProfile Profile(RecipeRuntime runtime, GamePack pack)
    {
        var (_, profiles) = ReadContext(runtime, pack);
        var active = profiles.ActiveName;
        if (active is null)
            return Empty(runtime, pack, "No profile is active; run `rl recipe profiles use <name> --yes`.");
        var document = profiles.Read(active);
        return new ContentProfile(
            pack.EcosystemId,
            ContentInstanceIds.Single,
            $"{pack.DisplayName} ({active})",
            null,
            Entries(runtime, pack, document),
            Policy)
        {
            Sources = Sources(runtime, pack),
            Conflicts = Conflicts(pack, document),
        };
    }

    private static (LoaderLayout Layout, IContentProfiles Profiles) ReadContext(
        RecipeRuntime runtime,
        GamePack pack)
    {
        var app = pack.Game.Stores.Count == 0
            ? null
            : runtime.Discover(pack)?.FindApp(pack.Game.Stores[0].AppId);
        var layout = runtime.Layout(pack, app);
        var loader = runtime.Loader(pack, layout);
        return (layout, runtime.Profiles(pack, layout, loader));
    }

    private static ContentProfile Empty(RecipeRuntime runtime, GamePack pack, string? warning = null) =>
        new(
            pack.EcosystemId,
            ContentInstanceIds.Single,
            pack.DisplayName,
            null,
            [],
            Policy)
        {
            Sources = Sources(runtime, pack),
            Warnings = warning is null ? [] : [warning],
        };

    private static ContentEntry[] Entries(
        RecipeRuntime runtime,
        GamePack pack,
        ProfileDocument document)
    {
        var descriptor = RequireDescriptor(runtime, pack);
        var byKey = document.Packages
            .Where(package => !RecipePackageService.IsLoader(
                pack, package.Namespace, package.Name))
            .ToDictionary(package => package.Key, StringComparer.OrdinalIgnoreCase);
        var ordered = new List<string>(byKey.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in ProfileOrder.Effective(document))
        {
            if (byKey.ContainsKey(key) && seen.Add(key))
                ordered.Add(key);
        }
        foreach (var key in byKey.Keys.Order(StringComparer.OrdinalIgnoreCase))
        {
            if (seen.Add(key))
                ordered.Add(key);
        }
        return ordered
            .Select((key, index) =>
            {
                var package = byKey[key];
                return new ContentEntry(
                    $"{descriptor.PackageIdPrefix}{package.Namespace}/{package.Name}",
                    package.Name,
                    ContentKinds.Mod,
                    package.Version,
                    descriptor.Kind,
                    package.Enabled,
                    Pinned: true)
                {
                    Dependencies = Dependencies(runtime, pack, package.Dependencies),
                    Facts = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["namespace"] = package.Namespace,
                        ["name"] = package.Name,
                        ["fullName"] = package.FullName,
                        ["fileCount"] = package.Files.Count.ToString(CultureInfo.InvariantCulture),
                        ["loadOrder"] = index.ToString(CultureInfo.InvariantCulture),
                        ["modType"] = package.ModType,
                        ["installRule"] = package.InstallRule,
                        ["installChoices"] = string.Join(';', package.InstallChoices),
                    },
                };
            })
            .ToArray();
    }

    private static ContentConflict[] Conflicts(GamePack pack, ProfileDocument document)
    {
        var conflicts = new List<ContentConflict>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var installed = document.Packages
            .Where(package => !RecipePackageService.IsLoader(
                pack, package.Namespace, package.Name))
            .ToDictionary(package => package.Key, StringComparer.OrdinalIgnoreCase);
        foreach (var package in installed.Values)
        {
            foreach (var text in package.Dependencies)
            {
                var dependency = PackageDependency.Parse(text);
                var dependencyKey = dependency.Key;
                if (dependency.Namespace is null || dependency.Name is null
                    || dependencyKey is null)
                    continue;
                if (RecipePackageService.IsLoader(
                    pack, dependency.Namespace, dependency.Name))
                {
                    if (dependency.Version is { } required
                        && !string.Equals(
                            required, pack.Loader.Package.Version, StringComparison.Ordinal)
                        && seen.Add($"{package.Key}:loader"))
                    {
                        conflicts.Add(new ContentConflict(
                            package.Key,
                            "incompatible",
                            $"{package.Key} requires loader {dependency.Key}@{required}, but "
                            + $"the pack pins {pack.Loader.Package.Version}."));
                    }
                    continue;
                }
                if (!installed.ContainsKey(dependencyKey)
                    && seen.Add($"{package.Key}:{dependencyKey}"))
                {
                    conflicts.Add(new ContentConflict(
                        package.Key,
                        "missing",
                        $"{package.Key} requires {dependencyKey}"
                        + (dependency.Version is null ? string.Empty : "@" + dependency.Version)
                        + ", which is not installed."));
                }
            }
        }
        return conflicts.ToArray();
    }

    private static string[] Dependencies(
        RecipeRuntime runtime,
        GamePack pack,
        IReadOnlyList<string> dependencies)
    {
        var prefix = RequireDescriptor(runtime, pack).PackageIdPrefix;
        var result = new List<string>();
        foreach (var text in dependencies)
        {
            var dependency = PackageDependency.Parse(text);
            if (dependency.Namespace is not null && dependency.Name is not null)
                result.Add($"{prefix}{dependency.Namespace}/{dependency.Name}");
        }
        return result.ToArray();
    }

    private static ContentPackage[] CurrentPackages(RecipeRuntime runtime, GamePack pack) =>
        Profile(runtime, pack).Entries.Select(entry => new ContentPackage(
            entry.Id,
            entry.Name,
            entry.Kind,
            entry.Version,
            entry.Source,
            Summary: null)
        {
            Dependencies = entry.Dependencies
                .Select(id => new ContentPackageDependency(id))
                .ToArray(),
            Facts = entry.Facts,
        }).ToArray();

    private static string EntryToken(RecipeRuntime runtime, GamePack pack, string id)
    {
        var descriptor = RequireDescriptor(runtime, pack);
        var prefix = descriptor.PackageIdPrefix;
        if (!id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            || !PackageSpec.TryParse(id[prefix.Length..], out var spec))
        {
            throw new ContentCapabilityException(
                ContentErrorCodes.InvalidPackage,
                $"'{id}' is not a {descriptor.Kind} entry id; use "
                + $"{prefix}Namespace/Name.");
        }
        return spec.Key;
    }

    private static PackageSourceDescriptor RequireDescriptor(RecipeRuntime runtime, GamePack pack) =>
        runtime.SourceDescriptor(pack)
        ?? throw new ContentCapabilityException(
            ContentErrorCodes.Unresolvable,
            $"Package source '{pack.Source.Kind}' has no registered provider.");

    /// <summary>The platform-facing source rows for one pack's provider.</summary>
    private static ContentSource[] Sources(RecipeRuntime runtime, GamePack pack)
    {
        var descriptor = runtime.SourceDescriptor(pack);
        return descriptor is null
            ? []
            : [new ContentSource(descriptor.Kind, descriptor.BaseUri, descriptor.Description)];
    }

    private static void ValidateInstance(string? instanceId)
    {
        if (!string.IsNullOrWhiteSpace(instanceId)
            && !string.Equals(
                instanceId, ContentInstanceIds.Single, StringComparison.OrdinalIgnoreCase))
        {
            throw new ContentCapabilityException(
                ContentErrorCodes.NoInstance,
                $"A recipe pack has one content instance, "
                + $"'{ContentInstanceIds.Single}', not '{instanceId}'.");
        }
    }

    private static void ValidateUpdateInstance(string? instanceId, GamePack pack)
    {
        if (!string.IsNullOrWhiteSpace(instanceId)
            && !string.Equals(
                instanceId, ContentInstanceIds.Single, StringComparison.OrdinalIgnoreCase))
        {
            throw new ContentUpdateException(
                ContentUpdateErrorCodes.NoInstance,
                $"Recipe pack '{pack.Id}' has one content instance, "
                + $"'{ContentInstanceIds.Single}', not '{instanceId}'.");
        }
    }

    private static void ValidateCaptureInstance(string? instanceId)
    {
        if (!string.IsNullOrWhiteSpace(instanceId)
            && !string.Equals(
                instanceId, ContentInstanceIds.Single, StringComparison.OrdinalIgnoreCase))
        {
            throw new CaptureException(
                CaptureErrorCodes.NoSource,
                $"Recipe pack captures belong to instance "
                + $"'{ContentInstanceIds.Single}', not '{instanceId}'.");
        }
    }

    private static string MapCode(string? code) => code switch
    {
        RecipePackageCodes.Consent => ContentErrorCodes.ConsentRequired,
        RecipePackageCodes.Argument
            or RecipePackageCodes.PackageMissing
            or RecipePackageCodes.PackageConflict => ContentErrorCodes.InvalidPackage,
        _ => ContentErrorCodes.Unresolvable,
    };
}

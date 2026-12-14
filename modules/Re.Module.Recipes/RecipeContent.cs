using System.Globalization;
using Re.GameFamilies.Content;
using Re.GameFamilies.Loaders;
using Re.GameKit;
using Re.Product;

namespace Re.Module.Recipes;

/// <summary>The stable conflict codes this adapter emits and the explicit map to the platform's
/// neutral conflict kinds.</summary>
internal static class RecipeConflictKinds
{
    internal const string Missing = "missing";
    internal const string Incompatible = "incompatible";
    internal const string Version = "version";
    internal const string MissingVersion = "missing-version";
    internal const string InvalidPackage = "invalid-package";
    internal const string InvalidPolicy = "invalid-policy";
    internal const string Provider = "provider";
    internal const string Unreadable = "unreadable";

    internal static readonly ContentConflictKindMap Map = new(
        new KeyValuePair<string, string>[]
        {
            new(Missing, ContentSortConflictKinds.Missing),
            new(Incompatible, ContentSortConflictKinds.Incompatible),
            new(Version, ContentSortConflictKinds.Incompatible),
            new(MissingVersion, ContentSortConflictKinds.Missing),
            new(InvalidPackage, ContentSortConflictKinds.Other),
            new(InvalidPolicy, ContentSortConflictKinds.Other),
            new(Provider, ContentSortConflictKinds.Other),
            new(Unreadable, ContentSortConflictKinds.Other),
        });
}

/// <summary>The platform-facing projection of one recipe pack. It maps the pack's named
/// package-source profiles onto <see cref="IContentGame"/>, <see cref="IContentEdit"/>,
/// <see cref="IContentApply"/> and <see cref="IContentUpdate"/>, and exposes the pack's local
/// launcher layout to backup and its Steam screenshot folder to captures. Reads use the same
/// profile primitives as the commands; no surface invents a game fact.</summary>
internal static class RecipeContent
{
    private static readonly ContentPolicy Policy = new(
        Install: ContentVersionPolicies.Latest,
        Pack: ContentVersionPolicies.Exact,
        ResolveDependencies: true,
        CheckUpdates: true);

    private static readonly string[] ScreenshotExtensions = [".png", ".jpg", ".jpeg"];

    internal readonly record struct InstanceTarget(
        string InstanceId,
        string? ProfileName,
        bool IsAlias);

    internal static string CanonicalInstanceId(GamePack pack, string profileName) =>
        $"{pack.Id}/{profileName}";

    internal static string NormalizeInstanceId(string? instanceId) =>
        string.IsNullOrWhiteSpace(instanceId) ? ContentInstanceIds.Single : instanceId;

    internal static bool IsInstallAlias(string? instanceId) =>
        string.IsNullOrWhiteSpace(instanceId)
        || string.Equals(instanceId.Trim(), ContentInstanceIds.Single, StringComparison.OrdinalIgnoreCase);

    internal static bool TryParseInstanceTarget(
        GamePack pack,
        string? instanceId,
        out string? profileName,
        out string targetId,
        out string error)
    {
        profileName = null;
        error = string.Empty;
        if (IsInstallAlias(instanceId))
        {
            targetId = ContentInstanceIds.Single;
            return true;
        }
        var text = instanceId!.Trim();
        var slash = text.IndexOf('/', StringComparison.Ordinal);
        if (slash < 0)
        {
            targetId = text;
            error = $"'{text}' is not a content instance of pack '{pack.Id}'; use "
                + $"'{ContentInstanceIds.Single}' or '{pack.Id}/<profile>'.";
            return false;
        }
        var id = text[..slash];
        var name = text[(slash + 1)..];
        if (!string.Equals(id, pack.Id, StringComparison.Ordinal))
        {
            targetId = text;
            error = $"Content instance '{text}' belongs to pack '{id}', not '{pack.Id}'.";
            return false;
        }
        if (!PathSafety.TryFileStem(name, 64, out var reason))
        {
            targetId = text;
            error = $"'{text}' does not name a valid profile: {reason}.";
            return false;
        }
        profileName = name;
        targetId = CanonicalInstanceId(pack, name);
        return true;
    }

    internal static bool TryResolveInstance(
        GamePack pack,
        IContentProfiles profiles,
        string? instanceId,
        bool requireExistingProfile,
        out InstanceTarget target,
        out string error)
    {
        if (!TryParseInstanceTarget(pack, instanceId, out var profileName, out var targetId, out error))
        {
            target = default;
            return false;
        }
        if (IsInstallAlias(instanceId))
        {
            target = new InstanceTarget(ContentInstanceIds.Single, profiles.ActiveName, IsAlias: true);
            return true;
        }
        if (requireExistingProfile && !ProfileExists(profiles, profileName!))
        {
            target = default;
            error = $"Profile '{profileName}' does not exist for pack '{pack.Id}'.";
            return false;
        }
        target = new InstanceTarget(targetId, profileName, IsAlias: false);
        return true;
    }

    internal static bool IsKnownInstance(
        RecipeRuntime runtime,
        GamePack pack,
        string? instanceId)
    {
        if (IsInstallAlias(instanceId))
            return true;
        if (!TryParseInstanceTarget(pack, instanceId, out var profileName, out _, out _))
            return false;
        try
        {
            var (_, profiles) = ReadContext(runtime, pack);
            return profileName is not null && ProfileExists(profiles, profileName);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return false;
        }
    }

    private static bool ProfileExists(IContentProfiles profiles, string name) =>
        profiles.List().Any(profile => string.Equals(profile.Name, name, StringComparison.Ordinal));

    private static InstanceTarget ResolveContentTarget(
        GamePack pack,
        IContentProfiles profiles,
        string? instanceId)
    {
        if (!TryResolveInstance(
                pack,
                profiles,
                instanceId,
                requireExistingProfile: true,
                out var target,
                out var error))
        {
            throw new ContentCapabilityException(ContentErrorCodes.NoInstance, error);
        }
        return target;
    }

    /// <summary>Content entries for every named profile, excluding the loader package. The platform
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
            var (_, profiles) = ReadContext(runtime, pack);
            var summaries = profiles.List();
            if (summaries.Count == 0)
            {
                return Task.FromResult<IReadOnlyList<ContentProfile>>(
                [
                    Empty(
                        runtime,
                        pack,
                        "No profile is active; run `rl recipe profiles use <name> --yes`."),
                ]);
            }
            var active = profiles.ActiveName;
            var result = new List<ContentProfile>(summaries.Count);
            foreach (var summary in summaries)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var document = profiles.Read(summary.Name);
                    result.Add(Profile(
                        runtime,
                        pack,
                        active,
                        summary.Name,
                        document));
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    result.Add(Empty(
                        runtime,
                        pack,
                        $"The profile '{summary.Name}' could not be read: {exception.Message}",
                        summary.Name,
                        summary.Active));
                }
            }
            return Task.FromResult<IReadOnlyList<ContentProfile>>(result);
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
        if (!IsInstallAlias(query.InstanceId))
        {
            var (_, profiles) = ReadContext(runtime, pack);
            _ = ResolveContentTarget(pack, profiles, query.InstanceId);
        }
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
                Conflicts =
                [
                    new ContentConflict(pack.EcosystemId, RecipeConflictKinds.Unreadable, failure),
                ],
            };
        }
        var (_, profiles) = ReadContext(runtime, pack);
        var target = ResolveContentTarget(pack, profiles, request.InstanceId);
        if (request.Selections.Count == 0)
        {
            return new ContentResolution(
                true,
                CurrentPackages(runtime, pack, target.ProfileName));
        }

        var resolution = await new RecipePackageService(runtime)
            .ResolveAsync(
                pack,
                request.Selections,
                request.Policy,
                target.InstanceId,
                ct)
            .ConfigureAwait(false);
        return resolution.Resolution;
    }

    /// <summary>Installs the exact closure after the platform's confirmation and network grant.
    /// It writes into the resolved profile; the active-profile alias creates the default profile
    /// only after consent.</summary>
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
        var (_, profiles) = ReadContext(runtime, pack);
        var target = ResolveContentTarget(pack, profiles, request.InstanceId);
        if (runtime.EffectfulRefusal(pack) is { } refusal)
            throw new ContentCapabilityException(ContentErrorCodes.Unresolvable, refusal);
        if (request.Selections.Count == 0)
        {
            return new ContentApplyResult(
                false,
                CurrentPackages(runtime, pack, target.ProfileName),
                ["No selections were named; the profile was not changed."]);
        }

        progress?.Report(new ContentApplyProgress(ContentApplyStages.Resolve));
        var resolution = await new RecipePackageService(runtime)
            .ResolveAsync(
                pack,
                request.Selections,
                request.Policy,
                target.InstanceId,
                ct)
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
        var profileName = target.IsAlias
            ? target.ProfileName
                ?? context.Profiles.ActiveName
                ?? context.Profiles.EnsureDefaultActive()
            : target.ProfileName!;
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

    /// <summary>Toggles installed package ids in the resolved profile.</summary>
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
        var (_, profiles) = ReadContext(runtime, pack);
        var target = ResolveContentTarget(pack, profiles, request.InstanceId);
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
        var profileName = target.ProfileName;
        if (target.IsAlias && profileName is null)
            profileName = runtime.InspectContext(pack, ct).Profiles.EnsureDefaultActive();
        var change = await new RecipePackageService(runtime)
            .SetEnabledAsync(pack, profileName!, tokens, request.Enabled, force: false, ct)
            .ConfigureAwait(false);
        if (!change.Succeeded)
        {
            throw new ContentCapabilityException(
                MapCode(change.Code),
                change.Detail);
        }
        return Profile(runtime, pack, profileName!);
    }

    /// <summary>Replaces the resolved profile's load order after the loader family declares that
    /// it consumes one. The order must name every enabled package exactly once.</summary>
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
        var (_, profiles) = ReadContext(runtime, pack);
        var target = ResolveContentTarget(pack, profiles, request.InstanceId);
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
        var profileName = target.ProfileName
            ?? throw new ContentCapabilityException(
                ContentErrorCodes.NoInstance,
                "No profile is active; create or select one first.");
        var tokens = request.EntryIds
            .Select(id => EntryToken(runtime, pack, id))
            .ToArray();
        try
        {
            _ = profiles.SetLoadOrder(profileName, tokens);
        }
        catch (Exception exception) when (exception is IOException
            or InvalidDataException
            or InvalidOperationException
            or FileNotFoundException)
        {
            throw new ContentCapabilityException(ContentErrorCodes.InvalidPackage, exception.Message);
        }
        return Task.FromResult(Profile(runtime, pack, profileName));
    }

    /// <summary>Computes a deterministic dependency-first order for the resolved profile. It is a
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
        var (_, profiles) = ReadContext(runtime, pack);
        var target = ResolveContentTarget(pack, profiles, request.InstanceId);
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
        var profileName = target.ProfileName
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
                    $"Profile '{profileName}' has a dependency cycle at '{key}'.");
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
            _ = profiles.SetLoadOrder(profileName, order);
        }
        catch (Exception exception) when (exception is IOException
            or InvalidDataException
            or InvalidOperationException
            or FileNotFoundException)
        {
            throw new ContentCapabilityException(ContentErrorCodes.InvalidPackage, exception.Message);
        }
        return Task.FromResult(Profile(runtime, pack, profileName));
    }

    /// <summary>Reads the resolved profile against the provider without touching the loader or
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
        if (!TryParseInstanceTarget(
                pack,
                instanceId,
                out _,
                out _,
                out var instanceError))
        {
            throw new ContentUpdateException(ContentUpdateErrorCodes.NoInstance, instanceError);
        }
        if (failure is not null)
            throw new ContentUpdateException(ContentUpdateErrorCodes.CheckFailed, failure);
        try
        {
            var (_, profiles) = ReadContext(runtime, pack);
            if (!TryResolveInstance(
                    pack,
                    profiles,
                    instanceId,
                    requireExistingProfile: true,
                    out var target,
                    out var resolveError))
            {
                throw new ContentUpdateException(
                    ContentUpdateErrorCodes.NoInstance,
                    resolveError);
            }
            if (target.ProfileName is null)
            {
                return new ContentUpdateCheck(
                    pack.EcosystemId,
                    target.InstanceId,
                    null,
                    null,
                    false,
                    "No profile is active, so there is no managed content to update.",
                    []);
            }
            var document = profiles.Read(target.ProfileName!);
            var rows = await new RecipePackageService(runtime)
                .OutdatedAsync(pack, document, ct)
                .ConfigureAwait(false);
            var changes = rows
                .Select(row => $"{row.Namespace}/{row.Name} {row.Installed} -> {row.Latest}")
                .ToArray();
            return new ContentUpdateCheck(
                pack.EcosystemId,
                target.InstanceId,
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

    /// <summary>Applies the resolved profile's outdated packages through the same resolver and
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
        if (!TryParseInstanceTarget(
                pack,
                request.InstanceId,
                out _,
                out _,
                out var instanceError))
        {
            throw new ContentUpdateException(ContentUpdateErrorCodes.NoInstance, instanceError);
        }
        if (failure is not null)
            throw new ContentUpdateException(ContentUpdateErrorCodes.ApplyFailed, failure);
        var (_, profiles) = ReadContext(runtime, pack);
        if (!TryResolveInstance(
                pack,
                profiles,
                request.InstanceId,
                requireExistingProfile: true,
                out var target,
                out var resolveError))
        {
            throw new ContentUpdateException(
                ContentUpdateErrorCodes.NoInstance,
                resolveError);
        }
        if (runtime.EffectfulRefusal(pack) is { } refusal)
            throw new ContentUpdateException(ContentUpdateErrorCodes.ApplyFailed, refusal);
        var profileName = target.ProfileName;
        if (target.IsAlias && profileName is null)
            profileName = profiles.EnsureDefaultActive();

        progress?.Report(new ContentUpdateProgress("update"));
        var change = await new RecipePackageService(runtime)
            .UpdateAsync(pack, profileName!, [], all: true, ct)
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
            target.InstanceId,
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
        var (_, profiles) = ReadContext(runtime, pack);
        if (!TryResolveInstance(
                pack,
                profiles,
                instanceId,
                requireExistingProfile: true,
                out var target,
                out var error))
        {
            throw new CaptureException(CaptureErrorCodes.NoSource, error);
        }
        if (failure is not null)
            return [];
        if (RecipeRuntime.SteamAppId(pack) is not { } appId)
            return [];
        var steam = runtime.Discover(pack);
        return steam is null ? [] : RootsFor(steam.Root, appId, target.InstanceId);
    }

    /// <summary>The pure Steam screenshot layout, shared by the runtime and tests.</summary>
    internal static IReadOnlyList<CaptureRoot> RootsFor(
        string steamRoot,
        uint appId,
        string instanceId = ContentInstanceIds.Single)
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
                instanceId,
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
        return Profile(runtime, pack, active, active, document);
    }

    internal static ContentProfile Profile(
        RecipeRuntime runtime,
        GamePack pack,
        string profileName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileName);
        var (_, profiles) = ReadContext(runtime, pack);
        return Profile(runtime, pack, profiles.ActiveName, profileName, profiles.Read(profileName));
    }

    private static ContentProfile Profile(
        RecipeRuntime runtime,
        GamePack pack,
        string? activeName,
        string profileName,
        ProfileDocument document) =>
        new(
            pack.EcosystemId,
            CanonicalInstanceId(pack, profileName),
            $"{pack.DisplayName} ({profileName})",
            null,
            Entries(runtime, pack, document),
            Policy)
        {
            Sources = Sources(runtime, pack),
            Conflicts = Conflicts(pack, document),
            IsActive = string.Equals(activeName, profileName, StringComparison.Ordinal),
        };

    private static (LoaderLayout Layout, IContentProfiles Profiles) ReadContext(
        RecipeRuntime runtime,
        GamePack pack)
    {
        var app = RecipeRuntime.SteamAppId(pack) is { } appId
            ? runtime.Discover(pack)?.FindApp(appId)
            : null;
        var layout = runtime.Layout(pack, app);
        var loader = runtime.Loader(pack, layout);
        return (layout, runtime.Profiles(pack, layout, loader));
    }

    private static ContentProfile Empty(
        RecipeRuntime runtime,
        GamePack pack,
        string? warning = null,
        string? profileName = null,
        bool? isActive = null)
    {
        var profile = new ContentProfile(
            pack.EcosystemId,
            profileName is null
                ? ContentInstanceIds.Single
                : CanonicalInstanceId(pack, profileName),
            profileName is null
                ? pack.DisplayName
                : $"{pack.DisplayName} ({profileName})",
            null,
            [],
            Policy)
        {
            Sources = Sources(runtime, pack),
            Warnings = warning is null ? [] : [warning],
        };
        return isActive is { } active ? profile with { IsActive = active } : profile;
    }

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
                            RecipeConflictKinds.Incompatible,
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
                        RecipeConflictKinds.Missing,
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

    private static ContentPackage[] CurrentPackages(
        RecipeRuntime runtime,
        GamePack pack,
        string? profileName = null) =>
        (profileName is null ? Profile(runtime, pack) : Profile(runtime, pack, profileName))
            .Entries.Select(entry => new ContentPackage(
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

    private static string MapCode(string? code) => code switch
    {
        RecipePackageCodes.Consent => ContentErrorCodes.ConsentRequired,
        RecipePackageCodes.Argument
            or RecipePackageCodes.PackageMissing
            or RecipePackageCodes.PackageConflict => ContentErrorCodes.InvalidPackage,
        _ => ContentErrorCodes.Unresolvable,
    };
}

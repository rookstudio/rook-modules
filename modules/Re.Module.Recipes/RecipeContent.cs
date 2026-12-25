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
    internal const string Cycle = "cycle";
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
            new(Cycle, ContentSortConflictKinds.Cycle),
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
/// launcher layout to backup and its store capture roots to captures. Reads use the same
/// profile primitives as the commands; no surface invents a game fact.</summary>
internal static class RecipeContent
{
    private static readonly ContentPolicy Policy = new(
        Install: ContentVersionPolicies.Latest,
        Pack: ContentVersionPolicies.Exact,
        ResolveDependencies: true,
        CheckUpdates: true);

    internal readonly record struct InstanceTarget(
        string InstanceId,
        string? ProfileName,
        bool IsAlias);

    internal static string CanonicalInstanceId(GamePack pack, string profileName) =>
        $"{pack.Id}/{profileName}";

    /// <summary>The stable synthetic target id for a pack's vanilla launch. It cannot collide with
    /// the legacy <c>install</c> alias or a canonical <c>&lt;pack&gt;/&lt;profile&gt;</c> id.</summary>
    internal const string VanillaTargetId = "vanilla";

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
            var active = profiles.ActiveName;
            if (active is not null && !ProfileExists(profiles, active))
                active = null;
            target = new InstanceTarget(ContentInstanceIds.Single, active, IsAlias: true);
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
            && !string.Equals(
                query.Source.Trim(), descriptor.Kind, StringComparison.OrdinalIgnoreCase))
        {
            throw new ContentCapabilityException(
                ContentErrorCodes.Unresolvable,
                $"Unknown content source '{query.Source}' for pack '{pack.Id}'.");
        }
        var kind = string.IsNullOrWhiteSpace(query.Kind)
            ? ContentKinds.Mod
            : query.Kind.Trim();
        if (!string.Equals(kind, ContentKinds.Mod, StringComparison.OrdinalIgnoreCase))
            return [];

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
            var current = target.ProfileName is null
                ? Profile(runtime, pack)
                : Profile(runtime, pack, target.ProfileName);
            return new ContentResolution(true, CurrentPackages(current))
            {
                Warnings = current.Warnings,
            };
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
        {
            var detail = string.Join(
                " ",
                resolution.Resolution.Conflicts
                    .Select(conflict => conflict.Message)
                    .Where(message => !string.IsNullOrWhiteSpace(message)));
            throw new ContentCapabilityException(
                ContentErrorCodes.Unresolvable,
                string.IsNullOrWhiteSpace(detail)
                    ? "The requested content closure has a conflict."
                    : detail);
        }
        if (resolution.Pins.Count == 0)
            throw new ContentCapabilityException(
                ContentErrorCodes.Unresolvable,
                "The request resolved only the loader package; there is nothing to install.");

        var total = resolution.Pins.Count;
        progress?.Report(new ContentApplyProgress(ContentApplyStages.Download, 0, total));
        var context = runtime.InspectContext(pack, ct);
        string profileName;
        if (target.IsAlias)
        {
            var current = context.Profiles.ActiveName;
            profileName = !string.IsNullOrWhiteSpace(current)
                && ProfileExists(context.Profiles, current)
                    ? current
                    : context.Profiles.EnsureDefaultActive();
        }
        else if (target.ProfileName is { } named
            && ProfileExists(context.Profiles, named))
        {
            profileName = named;
        }
        else
        {
            throw new ContentCapabilityException(
                ContentErrorCodes.NoInstance,
                $"Profile '{target.ProfileName}' no longer exists for pack '{pack.Id}'.");
        }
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
        RequireNotRunning(runtime, pack, ct);
        if (request.EntryIds is null || request.EntryIds.Count == 0)
        {
            throw new ContentCapabilityException(
                ContentErrorCodes.InvalidPackage,
                $"Add at least one {RequireDescriptor(runtime, pack).PackageIdPrefix}"
                + "Namespace/Name entry id.");
        }

        var tokens = request.EntryIds
            .Select(id => EntryToken(runtime, pack, id))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var profileName = ResolveEditProfile(pack, profiles, target);
        var change = await new RecipePackageService(runtime)
            .SetEnabledAsync(pack, profileName, tokens, request.Enabled, force: false, ct)
            .ConfigureAwait(false);
        if (!change.Succeeded)
        {
            throw new ContentCapabilityException(
                MapCode(change.Code),
                change.Detail);
        }
        return Profile(runtime, pack, profileName);
    }

    /// <summary>Replaces the resolved profile's deployment order. The order must name every
    /// enabled package exactly once and must not place a required dependency after its dependent.
    /// A loader may additionally consume the same order at runtime, but file precedence always
    /// follows it.</summary>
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
        RequireNotRunning(runtime, pack, ct);
        var profileName = ResolveEditProfile(pack, profiles, target);
        var keys = request.EntryIds is null
            ? Array.Empty<string>()
            : request.EntryIds.Select(id => EntryToken(runtime, pack, id)).ToArray();
        SetValidatedOrder(pack, profiles, profileName, keys);
        return Task.FromResult(Profile(runtime, pack, profileName));
    }

    /// <summary>Computes a deterministic dependency-first deployment order for the resolved
    /// profile. It is a stable sort over the current order and requires conflicts to be fixed
    /// unless forced; a dependency cycle is always refused.</summary>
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
        RequireNotRunning(runtime, pack, ct);
        var profileName = ResolveEditProfile(pack, profiles, target);
        var document = profiles.Read(profileName);
        if (!TryDependencyFirstOrder(pack, document, out var order, out var cycle))
        {
            throw new ContentCapabilityException(
                ContentErrorCodes.InvalidPackage,
                $"Profile '{profileName}' has a dependency cycle at '{cycle}'.");
        }
        if (!request.Force)
        {
            var conflicts = Conflicts(runtime, pack, document);
            if (conflicts.Length > 0)
            {
                throw new ContentCapabilityException(
                    ContentErrorCodes.InvalidPackage,
                    $"{conflicts[0].Message} Fix the dependency conflict or re-run the sort "
                    + "with force.");
            }
        }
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
    /// manifest and active marker; the store install is external and is never claimed here.</summary>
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

    /// <summary>The pack's store integration owns its screenshot layout. The pack owns the app
    /// id; the path is a store platform fact, not a per-game guess.</summary>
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
        var store = runtime.StoreIntegration(pack);
        var appId = RecipeRuntime.StoreIdOf(pack);
        if (store is null || string.IsNullOrWhiteSpace(appId))
            return [];
        return store.CaptureRoots(appId, target.InstanceId);
    }

    internal static ContentProfile Profile(RecipeRuntime runtime, GamePack pack)
    {
        var (_, profiles) = ReadContext(runtime, pack);
        var active = profiles.ActiveName;
        if (active is null)
            return Empty(runtime, pack, "No profile is active; run `rl recipe profiles use <name> --yes`.");
        if (!ProfileExists(profiles, active))
        {
            return Empty(
                runtime,
                pack,
                $"The active profile '{active}' does not exist; select an existing profile.");
        }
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

    internal static string OrderDescription(RecipeRuntime runtime, GamePack pack)
    {
        var family = runtime.LoaderFamily(pack);
        var label = string.IsNullOrWhiteSpace(family?.Label)
            ? pack.Loader.Primitive
            : family!.Label;
        var order = family?.SupportsLoadOrder == true
            ? $"This sets the deployment order and the order sent to {label}."
            : $"This sets deployment order. {label} controls plugin startup.";
        return $"{order} Put dependencies first. For files of equal priority, the later mod wins.";
    }

    internal static void SetValidatedOrder(
        GamePack pack,
        IContentProfiles profiles,
        string profileName,
        IReadOnlyList<string> tokens)
    {
        ArgumentNullException.ThrowIfNull(pack);
        ArgumentNullException.ThrowIfNull(profiles);
        ArgumentException.ThrowIfNullOrWhiteSpace(profileName);
        ArgumentNullException.ThrowIfNull(tokens);
        var document = profiles.Read(profileName);
        var installed = document.Packages
            .Where(package => !RecipePackageService.IsLoader(
                pack, package.Namespace, package.Name))
            .ToDictionary(package => package.Key, StringComparer.OrdinalIgnoreCase);
        var enabled = installed.Values
            .Where(package => package.Enabled)
            .ToDictionary(package => package.Key, StringComparer.OrdinalIgnoreCase);
        if (tokens.Count == 0)
        {
            if (enabled.Count > 0)
            {
                throw new ContentCapabilityException(
                    ContentErrorCodes.InvalidPackage,
                    $"Name every enabled entry of profile '{profileName}', first to last.");
            }
            try
            {
                _ = profiles.SetLoadOrder(profileName, []);
            }
            catch (Exception exception) when (exception is IOException
                or InvalidDataException
                or InvalidOperationException
                or FileNotFoundException)
            {
                throw new ContentCapabilityException(
                    ContentErrorCodes.InvalidPackage, exception.Message);
            }
            return;
        }
        var order = new List<string>(tokens.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var token in tokens)
        {
            if (!TryMatchOrderToken(pack, installed, token, out var package))
            {
                throw new ContentCapabilityException(
                    ContentErrorCodes.InvalidPackage,
                    $"'{token}' is not an installed entry in profile '{profileName}'.");
            }
            if (!package.Enabled)
            {
                throw new ContentCapabilityException(
                    ContentErrorCodes.InvalidPackage,
                    $"'{package.Key}' is installed but disabled; enable it before ordering it.");
            }
            if (!seen.Add(package.Key))
            {
                throw new ContentCapabilityException(
                    ContentErrorCodes.InvalidPackage,
                    $"The order names '{package.Key}' more than once.");
            }
            order.Add(package.Key);
        }
        if (seen.Count != enabled.Count
            || enabled.Keys.Any(key => !seen.Contains(key)))
        {
            throw new ContentCapabilityException(
                ContentErrorCodes.InvalidPackage,
                "The order must name every enabled package exactly once; "
                + $"profile '{profileName}' has {enabled.Count} enabled package(s).");
        }
        if (!TryDependencyFirstOrder(pack, document, out _, out var cycle))
        {
            throw new ContentCapabilityException(
                ContentErrorCodes.InvalidPackage,
                $"Profile '{profileName}' has a dependency cycle at '{cycle}'.");
        }
        var positions = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < order.Count; index++)
            positions[order[index]] = index;
        foreach (var key in order)
        {
            var package = enabled[key];
            foreach (var text in package.Dependencies)
            {
                var dependency = PackageDependency.Parse(text);
                if (dependency.Key is not { } dependencyKey
                    || IsLoaderDependency(pack, dependency)
                    || !enabled.TryGetValue(dependencyKey, out var target))
                {
                    continue;
                }
                if (positions[target.Key] >= positions[package.Key])
                {
                    throw new ContentCapabilityException(
                        ContentErrorCodes.InvalidPackage,
                        $"Dependency '{target.Key}' must appear before '{package.Key}' in the "
                        + "deployment order.");
                }
            }
        }
        try
        {
            _ = profiles.SetLoadOrder(profileName, order);
        }
        catch (Exception exception) when (exception is IOException
            or InvalidDataException
            or InvalidOperationException
            or FileNotFoundException)
        {
            throw new ContentCapabilityException(
                ContentErrorCodes.InvalidPackage, exception.Message);
        }
    }

    internal static void NormalizeEnabledOrder(
        GamePack pack,
        IContentProfiles profiles,
        string profileName)
    {
        var document = profiles.Read(profileName);
        var enabled = document.Packages
            .Where(package => package.Enabled
                && !RecipePackageService.IsLoader(pack, package.Namespace, package.Name))
            .ToDictionary(package => package.Key, StringComparer.OrdinalIgnoreCase);
        if (enabled.Count < 2)
            return;
        var current = new List<string>(enabled.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in ProfileOrder.Effective(document))
        {
            if (enabled.TryGetValue(key, out var package) && seen.Add(package.Key))
                current.Add(package.Key);
        }
        foreach (var package in enabled.Values.OrderBy(package => package.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (seen.Add(package.Key))
                current.Add(package.Key);
        }
        if (!TryDependencyFirstOrder(pack, document, out var order, out _))
            return;
        if (order.SequenceEqual(current, StringComparer.OrdinalIgnoreCase))
            return;
        try
        {
            _ = profiles.SetLoadOrder(profileName, order);
        }
        catch (Exception exception) when (exception is IOException
            or InvalidDataException
            or InvalidOperationException
            or FileNotFoundException)
        {
            throw new ContentCapabilityException(
                ContentErrorCodes.InvalidPackage, exception.Message);
        }
    }

    private static bool TryMatchOrderToken(
        GamePack pack,
        IReadOnlyDictionary<string, InstalledPackage> installed,
        string? token,
        out InstalledPackage package)
    {
        package = null!;
        if (string.IsNullOrWhiteSpace(token))
            return false;
        var text = token.Trim();
        var prefix = pack.Source.Kind + ":";
        if (text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            text = text[prefix.Length..];
        if (installed.TryGetValue(text, out var byKey))
        {
            package = byKey;
            return true;
        }
        var byFull = installed.Values.FirstOrDefault(candidate =>
            string.Equals(candidate.FullName, text, StringComparison.OrdinalIgnoreCase)
            || string.Equals(candidate.FullVersion, text, StringComparison.OrdinalIgnoreCase));
        if (byFull is not null)
        {
            package = byFull;
            return true;
        }
        var byName = installed.Values
            .Where(candidate => string.Equals(
                candidate.Name, text, StringComparison.OrdinalIgnoreCase))
            .Take(2)
            .ToArray();
        if (byName.Length != 1)
            return false;
        package = byName[0];
        return true;
    }

    private static string ResolveEditProfile(
        GamePack pack,
        IContentProfiles profiles,
        InstanceTarget target)
    {
        if (target.ProfileName is { } name)
        {
            if (!ProfileExists(profiles, name))
            {
                throw new ContentCapabilityException(
                    ContentErrorCodes.NoInstance,
                    $"Profile '{name}' does not exist for pack '{pack.Id}'.");
            }
            return name;
        }
        throw new ContentCapabilityException(
            ContentErrorCodes.NoInstance,
            "No profile is active; create or select one first.");
    }

    private static void RequireNotRunning(
        RecipeRuntime runtime,
        GamePack pack,
        CancellationToken ct)
    {
        if (runtime.Inspect(pack, ct).Running)
        {
            throw new ContentCapabilityException(
                ContentErrorCodes.Unresolvable,
                $"{pack.DisplayName} is running. Close the game before changing packages.");
        }
    }

    private static bool IsLoaderDependency(GamePack pack, PackageDependency dependency) =>
        dependency.Namespace is not null
        && dependency.Name is not null
        && RecipePackageService.IsLoader(pack, dependency.Namespace, dependency.Name);

    private static bool TryDependencyFirstOrder(
        GamePack pack,
        ProfileDocument document,
        out string[] order,
        out string? cycle)
    {
        var enabled = document.Packages
            .Where(package => package.Enabled
                && !RecipePackageService.IsLoader(pack, package.Namespace, package.Name))
            .ToDictionary(package => package.Key, StringComparer.OrdinalIgnoreCase);
        var preferred = new List<string>(enabled.Count);
        var added = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in ProfileOrder.Effective(document))
        {
            if (enabled.TryGetValue(key, out var package) && added.Add(package.Key))
                preferred.Add(package.Key);
        }
        foreach (var package in enabled.Values.OrderBy(
                     package => package.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (added.Add(package.Key))
                preferred.Add(package.Key);
        }
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>(enabled.Count);
        string? foundCycle = null;
        bool Visit(string key)
        {
            var package = enabled[key];
            if (visited.Contains(package.Key))
                return true;
            if (!visiting.Add(package.Key))
            {
                foundCycle = package.Key;
                return false;
            }
            foreach (var text in package.Dependencies)
            {
                var dependency = PackageDependency.Parse(text);
                if (dependency.Key is not { } dependencyKey
                    || IsLoaderDependency(pack, dependency)
                    || !enabled.TryGetValue(dependencyKey, out var target))
                {
                    continue;
                }
                if (!Visit(target.Key))
                    return false;
            }
            visiting.Remove(package.Key);
            visited.Add(package.Key);
            result.Add(package.Key);
            return true;
        }
        foreach (var key in preferred)
        {
            if (!Visit(key))
            {
                order = [];
                cycle = foundCycle;
                return false;
            }
        }
        order = result.ToArray();
        cycle = null;
        return true;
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
            $"{pack.DisplayName} ({document.DisplayName ?? profileName})",
            null,
            Entries(runtime, pack, document),
            Policy)
        {
            OrderDescription = OrderDescription(runtime, pack),
            Sources = Sources(runtime, pack),
            Categories = Categories(runtime, pack),
            Conflicts = Conflicts(runtime, pack, document),
            IsActive = string.Equals(activeName, profileName, StringComparison.Ordinal),
        };

    private static (LoaderLayout Layout, IContentProfiles Profiles) ReadContext(
        RecipeRuntime runtime,
        GamePack pack)
    {
        var app = runtime.FindStoreApp(pack);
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
            OrderDescription = OrderDescription(runtime, pack),
            Sources = Sources(runtime, pack),
            Categories = Categories(runtime, pack),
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
        var enabledOrder = new List<string>(byKey.Count);
        var enabledSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in ProfileOrder.Effective(document))
        {
            if (byKey.TryGetValue(key, out var package)
                && package.Enabled
                && enabledSeen.Add(package.Key))
            {
                enabledOrder.Add(package.Key);
            }
        }
        foreach (var package in byKey.Values
                     .Where(package => package.Enabled)
                     .OrderBy(package => package.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (enabledSeen.Add(package.Key))
                enabledOrder.Add(package.Key);
        }
        var orderIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < enabledOrder.Count; index++)
            orderIndex[enabledOrder[index]] = index;
        var ordered = new List<string>(enabledOrder.Count + byKey.Count);
        ordered.AddRange(enabledOrder);
        foreach (var key in byKey.Keys.Order(StringComparer.OrdinalIgnoreCase))
        {
            if (!enabledSeen.Contains(key))
                ordered.Add(key);
        }
        return ordered
            .Select(key =>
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
                    Order = package.Enabled && orderIndex.TryGetValue(package.Key, out var order)
                        ? order
                        : null,
                    Dependencies = Dependencies(runtime, pack, package.Dependencies),
                    Facts = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["namespace"] = package.Namespace,
                        ["name"] = package.Name,
                        ["fullName"] = package.FullName,
                        ["fileCount"] = package.Files.Count.ToString(CultureInfo.InvariantCulture),
                        ["loadOrder"] = package.Enabled && orderIndex.TryGetValue(
                            package.Key, out var position)
                                ? position.ToString(CultureInfo.InvariantCulture)
                                : string.Empty,
                        ["modType"] = package.ModType,
                        ["installRule"] = package.InstallRule,
                        ["installChoices"] = string.Join(';', package.InstallChoices),
                    },
                };
            })
            .ToArray();
    }

    private static ContentConflict[] Conflicts(
        RecipeRuntime runtime,
        GamePack pack,
        ProfileDocument document)
    {
        var descriptor = RequireDescriptor(runtime, pack);
        var prefix = descriptor.PackageIdPrefix;
        var conflicts = new List<ContentConflict>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var installed = document.Packages
            .Where(package => !RecipePackageService.IsLoader(
                pack, package.Namespace, package.Name))
            .ToDictionary(package => package.Key, StringComparer.OrdinalIgnoreCase);
        var enabled = installed.Values
            .Where(package => package.Enabled)
            .OrderBy(package => package.Key, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var enabledByKey = enabled.ToDictionary(
            package => package.Key,
            StringComparer.OrdinalIgnoreCase);
        foreach (var package in enabled)
        {
            var entryId = $"{prefix}{package.Key}";
            foreach (var text in package.Dependencies)
            {
                var dependency = PackageDependency.Parse(text);
                if (dependency.Namespace is null || dependency.Name is null)
                    continue;
                var dependencyKey = dependency.Key;
                if (dependencyKey is null)
                    continue;
                if (IsLoaderDependency(pack, dependency))
                {
                    if (dependency.Version is { } required
                        && !string.Equals(
                            required, pack.Loader.Package.Version, StringComparison.Ordinal)
                        && seen.Add($"{package.Key}:loader:{required}"))
                    {
                        conflicts.Add(new ContentConflict(
                            entryId,
                            RecipeConflictKinds.Incompatible,
                            $"{package.Name} needs {dependencyKey} {required}. This pack uses {pack.Loader.Package.Version}."));
                    }
                    continue;
                }
                if (!installed.TryGetValue(dependencyKey, out var target))
                {
                    if (seen.Add($"{package.Key}:{dependencyKey}"))
                    {
                        conflicts.Add(new ContentConflict(
                            entryId,
                            RecipeConflictKinds.Missing,
                            $"{package.Key} requires {dependencyKey}"
                            + (dependency.Version is null
                                ? string.Empty
                                : "@" + dependency.Version)
                            + ", which is not installed."));
                    }
                    continue;
                }
                if (!target.Enabled)
                {
                    if (seen.Add($"{package.Key}:{dependencyKey}"))
                    {
                        conflicts.Add(new ContentConflict(
                            entryId,
                            RecipeConflictKinds.Missing,
                            $"{package.Key} requires {dependencyKey}, which is disabled."));
                    }
                    continue;
                }
                if (dependency.Version is { } requiredVersion
                    && !string.Equals(
                        requiredVersion, target.Version, StringComparison.Ordinal)
                    && seen.Add($"{package.Key}:{dependencyKey}:version"))
                {
                    conflicts.Add(new ContentConflict(
                        entryId,
                        RecipeConflictKinds.Incompatible,
                        $"{package.Key} requires {dependencyKey}@{requiredVersion}, but the "
                        + $"profile has {target.Version}."));
                }
            }
        }
        var state = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var stack = new List<string>();
        void Visit(string key)
        {
            if (state.TryGetValue(key, out var existing))
            {
                if (existing != 1)
                    return;
                var start = stack.FindIndex(item => string.Equals(
                    item, key, StringComparison.OrdinalIgnoreCase));
                if (start < 0)
                    start = 0;
                var cycle = stack.Skip(start)
                    .Select(member => enabledByKey[member].Key)
                    .ToArray();
                if (cycle.Length == 0)
                    return;
                var path = string.Join(" -> ", cycle.Append(cycle[0]));
                foreach (var member in cycle)
                {
                    if (seen.Add($"{member}:cycle"))
                    {
                        conflicts.Add(new ContentConflict(
                            $"{prefix}{member}",
                            RecipeConflictKinds.Cycle,
                            $"Dependency cycle: {path}."));
                    }
                }
                return;
            }
            state[key] = 1;
            stack.Add(key);
            if (enabledByKey.TryGetValue(key, out var package))
            {
                foreach (var text in package.Dependencies)
                {
                    var dependency = PackageDependency.Parse(text);
                    if (dependency.Key is { } dependencyKey
                        && !IsLoaderDependency(pack, dependency)
                        && enabledByKey.ContainsKey(dependencyKey))
                    {
                        Visit(dependencyKey);
                    }
                }
            }
            stack.RemoveAt(stack.Count - 1);
            state[key] = 2;
        }
        foreach (var key in enabledByKey.Keys.OrderBy(
                     key => key, StringComparer.OrdinalIgnoreCase))
        {
            Visit(key);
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
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var text in dependencies)
        {
            var dependency = PackageDependency.Parse(text);
            if (dependency.Namespace is null || dependency.Name is null
                || IsLoaderDependency(pack, dependency))
            {
                continue;
            }
            var id = $"{prefix}{dependency.Namespace}/{dependency.Name}";
            if (seen.Add(id))
                result.Add(id);
        }
        return result.ToArray();
    }

    private static ContentPackage[] CurrentPackages(
        RecipeRuntime runtime,
        GamePack pack,
        string? profileName = null) =>
        CurrentPackages(profileName is null
            ? Profile(runtime, pack)
            : Profile(runtime, pack, profileName));

    private static ContentPackage[] CurrentPackages(ContentProfile profile) =>
        profile.Entries.Select(entry => new ContentPackage(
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
        if (string.IsNullOrWhiteSpace(id)
            || !id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            || !PackageSpec.TryParse(id[prefix.Length..], out var spec)
            || spec.Version is not null)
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

    /// <summary>The browsable categories for one profile. A pack that names a provider gets a
    /// Mods category with that real source; when the provider module is absent the same catalog is
    /// listed with the truthful unavailable reason so the empty state explains itself without
    /// inventing a source name.</summary>
    internal static ContentCategory[] Categories(RecipeRuntime runtime, GamePack pack)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(pack);
        var descriptor = runtime.SourceDescriptor(pack);
        var kind = descriptor?.Kind ?? pack.Source.Kind;
        var title = descriptor?.DisplayName ?? SourceTitle(kind);
        string? unavailable = descriptor is null
            ? $"Package source '{pack.Source.Kind}' has no registered provider."
            : null;
        return
        [
            new ContentCategory(
                ContentKinds.Mod,
                "Mods",
                [new ContentCatalog(kind, title, unavailable)]),
        ];
    }

    private static string SourceTitle(string kind) =>
        string.IsNullOrWhiteSpace(kind)
            ? "Catalog"
            : char.ToUpperInvariant(kind[0]) + kind[1..];

    private static string MapCode(string? code) => code switch
    {
        RecipePackageCodes.Consent => ContentErrorCodes.ConsentRequired,
        RecipePackageCodes.Argument
            or RecipePackageCodes.PackageMissing
            or RecipePackageCodes.PackageConflict => ContentErrorCodes.InvalidPackage,
        _ => ContentErrorCodes.Unresolvable,
    };
}

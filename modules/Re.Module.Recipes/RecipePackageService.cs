using System.Text.Json;
using Re.GameFamilies.Content;
using Re.GameFamilies.Loaders;
using Re.GameKit;
using Re.Product;
using Re.Vocab.Core;

namespace Re.Module.Recipes;

/// <summary>One exact package a share or apply request names.</summary>
internal sealed record RecipePackagePin(
    string Namespace,
    string Name,
    string Version,
    bool Enabled)
{
    /// <summary>Explicit headless choices recorded for this package, as group=value lines.</summary>
    public IReadOnlyList<string> Choices { get; init; } = [];

    /// <summary>The provider plan hash recorded for this package, empty when no rule computed
    /// one. Update and share replay it with the package's own choices.</summary>
    public string InstallPlanHash { get; init; } = string.Empty;

    /// <summary>The materialization priority carried through a share or update.</summary>
    public int Priority { get; init; }
}

/// <summary>The stable outcome of a mod lifecycle operation. <see cref="Code"/> is null for a
/// successful change and one of the <see cref="RecipePackageCodes"/> constants otherwise.</summary>
internal sealed record RecipePackageChange(
    bool Succeeded,
    string? Code,
    string Detail,
    IReadOnlyList<string> Packages,
    IReadOnlyList<string> Warnings)
    : RecipeCommandResult(
        Succeeded,
        FieldsOf(Succeeded, Code, Detail, Packages, Warnings),
        new RecipePackageResultPayload(Succeeded, Code, Detail, Packages, Warnings),
        Succeeded
            ? null
            : FailureError(Code, Detail))
{
    public static RecipePackageChange Failed(
        string code,
        string detail,
        IReadOnlyList<string>? warnings = null) =>
        new(false, code, detail, [], warnings ?? []);

    private static IReadOnlyList<ResultField> FieldsOf(
        bool succeeded,
        string? code,
        string detail,
        IReadOnlyList<string> packages,
        IReadOnlyList<string> warnings) =>
    [
        new("Succeeded", succeeded ? "yes" : "no"),
        new("Code", code),
        new("Detail", detail),
        .. packages.Select(package => new ResultField("Package", package)),
        .. warnings.Select(warning => new ResultField("Warning", warning)),
    ];
}

/// <summary>One package-source search hit.</summary>
internal sealed record RecipeSearchRow(
    string Namespace,
    string Name,
    string FullName,
    string? Description,
    long Downloads,
    DateTimeOffset? Updated,
    bool Deprecated);

/// <summary>One installed package whose latest release is newer than the profile.</summary>
internal sealed record RecipeOutdatedRow(
    string Namespace,
    string Name,
    string Installed,
    string Latest,
    bool Enabled);

/// <summary>One read-only resolution: the platform-shaped plan and the exact pins an apply would
/// write. The pins are empty when the request only asks for the current profile.</summary>
internal sealed record RecipeResolution(
    ContentResolution Resolution,
    IReadOnlyList<RecipePackagePin> Pins);

/// <summary>The stable codes a recipe mod operation returns.</summary>
internal static class RecipePackageCodes
{
    public const string Consent = "RECIPE_CONSENT";
    public const string Argument = "RECIPE_ARGUMENT";
    public const string Refused = "RECIPE_REFUSED";
    public const string GameRunning = "RECIPE_GAME_RUNNING";
    public const string ProfileMissing = "RECIPE_PROFILE_MISSING";
    public const string PackageMissing = "RECIPE_PACKAGE_MISSING";
    public const string PackageConflict = "RECIPE_PACKAGE_CONFLICT";
    public const string PackageCollision = "RECIPE_PACKAGE_COLLISION";
    public const string PackageVersion = "RECIPE_PACKAGE_VERSION";
    public const string PackageArchive = "RECIPE_PACKAGE_ARCHIVE";
    public const string InstallPlan = "RECIPE_INSTALL_PLAN";
    public const string EditUnsupported = "RECIPE_EDIT_UNSUPPORTED";
    public const string LoaderRequirement = "RECIPE_LOADER_REQUIREMENT";
    public const string LoaderNotInstalled = "RECIPE_LOADER_NOT_INSTALLED";
    public const string LoaderIntegrity = "RECIPE_LOADER_INTEGRITY";
    public const string WriteRefused = "RECIPE_WRITE_REFUSED";
    public const string Source = "RECIPE_SOURCE";
    public const string SourceNotFound = "RECIPE_SOURCE_NOT_FOUND";
    public const string SourceRateLimited = "RECIPE_SOURCE_RATE_LIMITED";
    public const string SourceNetwork = "RECIPE_SOURCE_NETWORK";
    public const string Provider = "RECIPE_PROVIDER";
    public const string LaunchBlocked = "RECIPE_LAUNCH_BLOCKED";
    public const string LaunchGateFailed = "RECIPE_LAUNCH_GATE_FAILED";
}

/// <summary>The mod lifecycle over one pack's active (or named) profile: search, outdated, update,
/// enable/disable, exact apply and repair. Every mutation is planned first and written through the
/// profile journal; only files whose recorded hash still matches are removed. It never writes
/// outside the profile roots and never invents a package identity.</summary>
internal sealed class RecipePackageService
{
    private readonly RecipeRuntime _runtime;
    private readonly Func<GamePack, IPackageSource> _sources;

    public RecipePackageService(
        RecipeRuntime runtime,
        Func<GamePack, IPackageSource>? sources = null)
    {
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _sources = sources ?? (pack => _runtime.CreateSource(pack));
    }

    public async Task<IReadOnlyList<RecipeSearchRow>> SearchAsync(
        GamePack pack,
        string query,
        int limit,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(pack);
        var client = _sources(pack);
        using var lease = client as IDisposable;
        var page = await client.SearchAsync(
            query?.Trim() ?? string.Empty,
            Math.Clamp(limit, 1, 100),
            ct).ConfigureAwait(false);
        return page.Packages
            .Select(package => new RecipeSearchRow(
                package.Namespace,
                package.Name,
                package.FullName,
                package.Description,
                package.DownloadCount,
                package.LastUpdated,
                package.Deprecated))
            .ToArray();
    }

    public Task<IReadOnlyList<RecipeOutdatedRow>> OutdatedAsync(
        GamePack pack,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(pack);
        var context = _runtime.InspectContext(pack, ct);
        var profileName = context.Profiles.ActiveName;
        return profileName is null
            ? Task.FromResult<IReadOnlyList<RecipeOutdatedRow>>([])
            : OutdatedAsync(pack, context.Profiles.Read(profileName), ct);
    }

    /// <summary>Checks one named profile instead of the active one.</summary>
    public Task<IReadOnlyList<RecipeOutdatedRow>> OutdatedAsync(
        GamePack pack,
        string profileName,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(pack);
        ArgumentException.ThrowIfNullOrWhiteSpace(profileName);
        var context = _runtime.InspectContext(pack, ct);
        return OutdatedAsync(pack, context.Profiles.Read(profileName), ct);
    }

    /// <summary>The same check over an already-read profile, so a read-only platform surface can
    /// answer without inspecting the loader or touching the layout.</summary>
    public async Task<IReadOnlyList<RecipeOutdatedRow>> OutdatedAsync(
        GamePack pack,
        ProfileDocument document,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(pack);
        ArgumentNullException.ThrowIfNull(document);
        var client = _sources(pack);
        using var lease = client as IDisposable;
        var rows = new List<RecipeOutdatedRow>();
        foreach (var package in document.Packages.OrderBy(
            package => package.Key,
            StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            if (IsLoader(pack, package.Namespace, package.Name))
                continue;
            var latest = await client.GetLatestAsync(
                package.Namespace, package.Name, ct).ConfigureAwait(false);
            if (CompareVersions(latest.Version, package.Version) <= 0)
                continue;
            rows.Add(new RecipeOutdatedRow(
                package.Namespace,
                package.Name,
                package.Version,
                latest.Version,
                package.Enabled));
        }
        return rows;
    }

    /// <summary>Resolves platform selections into one exact closure without writing. It reuses the
    /// source's exact resolver, so the plan and a later apply cannot disagree on versions or
    /// dependencies.</summary>
    public Task<RecipeResolution> ResolveAsync(
        GamePack pack,
        IReadOnlyList<ContentSelection> selections,
        string policy,
        CancellationToken ct) =>
        ResolveAsync(pack, selections, policy, ContentInstanceIds.Single, ct);

    /// <summary>Resolves platform selections and names the requested instance id in the next
    /// command.</summary>
    public Task<RecipeResolution> ResolveAsync(
        GamePack pack,
        IReadOnlyList<ContentSelection> selections,
        string policy,
        string? instanceId,
        CancellationToken ct) =>
        ResolveCoreAsync(pack, selections, policy, client: null, instanceId, ct);

    private async Task<RecipeResolution> ResolveCoreAsync(
        GamePack pack,
        IReadOnlyList<ContentSelection> selections,
        string policy,
        IPackageSource? client,
        string? instanceId,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(pack);
        ArgumentNullException.ThrowIfNull(selections);
        var conflicts = new List<ContentConflict>();
        var warnings = new List<string>();
        if (!IsPolicy(policy))
        {
            conflicts.Add(new ContentConflict(
                string.Empty,
                RecipeConflictKinds.InvalidPolicy,
                $"Unknown content policy '{policy}'. Use exact, latest or latest-compatible."));
            return EmptyResolution(conflicts, warnings);
        }

        var descriptor = _runtime.SourceDescriptor(pack);
        if (descriptor is null)
        {
            conflicts.Add(new ContentConflict(
                pack.Id,
                RecipeConflictKinds.Provider,
                $"Package source '{pack.Source.Kind}' has no registered provider."));
            return EmptyResolution(conflicts, warnings);
        }
        var prefix = descriptor.PackageIdPrefix;
        var tokens = new List<string>();
        var enabled = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var selectedVersions = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var selection in selections)
        {
            if (!TrySelection(
                    selection,
                    policy,
                    descriptor,
                    out var token,
                    out var key,
                    out var version,
                    out var conflict))
            {
                conflicts.Add(conflict!);
                continue;
            }
            if (selectedVersions.TryGetValue(key, out var existing)
                && !string.Equals(existing, version, StringComparison.Ordinal))
            {
                conflicts.Add(new ContentConflict(
                    $"{prefix}{key}",
                    RecipeConflictKinds.Version,
                    $"{key} is selected at both {existing ?? "latest"} and "
                    + $"{version ?? "latest"}."));
                continue;
            }
            selectedVersions[key] = version;
            enabled[key] = selection.Enabled;
            if (!tokens.Contains(token, StringComparer.OrdinalIgnoreCase))
                tokens.Add(token);
        }
        if (conflicts.Count > 0)
            return EmptyResolution(conflicts, warnings);
        if (tokens.Count == 0)
            return EmptyResolution([], warnings);

        var ownedClient = client ?? _sources(pack);
        using var lease = client is null ? ownedClient as IDisposable : null;
        PackageResolution resolution;
        try
        {
            resolution = await ownedClient.ResolveAsync(
                    tokens,
                    new PackageIdentity(
                        pack.Loader.Package.Owner,
                        pack.Loader.Package.Name),
                    ct)
                .ConfigureAwait(false);
        }
        catch (PackageSourceException exception)
        {
            conflicts.Add(new ContentConflict(
                string.Join(", ", selections.Select(item => item.PackageId)),
                RecipeConflictKinds.Provider,
                exception.Message));
            return EmptyResolution(conflicts, warnings);
        }

        warnings.AddRange(resolution.Warnings);
        foreach (var requirement in resolution.LoaderRequirements)
        {
            if (requirement.Version is { } required
                && !string.Equals(
                    required, pack.Loader.Package.Version, StringComparison.Ordinal))
            {
                conflicts.Add(new ContentConflict(
                    $"{prefix}{requirement.Key}",
                    RecipeConflictKinds.Incompatible,
                    $"{requirement.Namespace}-{requirement.Name}@{required} is required, but pack '{pack.Id}' "
                    + $"pins {pack.Loader.Package.Owner}/{pack.Loader.Package.Name}"
                    + $"@{pack.Loader.Package.Version}."));
            }
        }

        var byKey = resolution.Versions.ToDictionary(
            version => version.Key,
            StringComparer.OrdinalIgnoreCase);
        var seenConflicts = new HashSet<string>(StringComparer.Ordinal);
        foreach (var version in resolution.Versions)
        {
            foreach (var dependency in version.Dependencies)
            {
                if (dependency.Namespace is null || dependency.Name is null)
                {
                    if (seenConflicts.Add($"{version.Key}:parse:{dependency.Specification}"))
                    {
                        conflicts.Add(new ContentConflict(
                            $"{prefix}{version.Namespace}/{version.Name}",
                            RecipeConflictKinds.Missing,
                            $"{version.Key} has a dependency this launcher cannot parse: "
                            + $"{dependency.Specification}."));
                    }
                    continue;
                }
                if (IsLoader(pack, dependency.Namespace, dependency.Name))
                    continue;
                if (dependency.Version is not { } required)
                {
                    if (seenConflicts.Add($"{version.Key}:{dependency.Key}:unversioned"))
                    {
                        conflicts.Add(new ContentConflict(
                            $"{prefix}{version.Namespace}/{version.Name}",
                            RecipeConflictKinds.Missing,
                            $"{version.Key} names dependency {dependency.Specification} without an "
                            + "exact version; pin the dependency version."));
                    }
                    continue;
                }
                if (!byKey.TryGetValue(dependency.Key!, out var resolved))
                {
                    if (seenConflicts.Add($"{version.Key}:{dependency.Key}:unresolved"))
                    {
                        conflicts.Add(new ContentConflict(
                            $"{prefix}{version.Namespace}/{version.Name}",
                            RecipeConflictKinds.Missing,
                            $"{version.Key} requires {dependency.Key}@{required}, which did not "
                            + "resolve."));
                    }
                    continue;
                }
                if (string.Equals(resolved.Version, required, StringComparison.Ordinal)
                    || !seenConflicts.Add($"{version.Key}:{dependency.Key}"))
                {
                    continue;
                }
                conflicts.Add(new ContentConflict(
                    $"{prefix}{version.Namespace}/{version.Name}",
                    RecipeConflictKinds.Version,
                    $"{version.Key} requires {dependency.Key}@{required}, but the closure "
                    + $"resolved {dependency.Key}@{resolved.Version}."));
            }
        }
        AddCycleConflicts(pack, resolution, prefix, conflicts, seenConflicts);

        var references = resolution.Requested
            .Concat(resolution.Dependencies)
            .GroupBy(reference => reference.Key, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .OrderBy(reference => reference.Key, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var pins = new List<RecipePackagePin>();
        foreach (var reference in references)
        {
            if (IsLoader(pack, reference.Namespace, reference.Name))
                continue;
            if (!byKey.TryGetValue(reference.Key, out var version))
            {
                warnings.Add($"{reference.Key} was requested but has no resolved version.");
                continue;
            }
            pins.Add(new RecipePackagePin(
                version.Namespace,
                version.Name,
                version.Version,
                enabled.GetValueOrDefault(reference.Key, true)));
        }

        var packages = pins
            .Select(pin => ToContentPackage(
                byKey[$"{pin.Namespace}/{pin.Name}"],
                descriptor,
                warnings))
            .ToArray();
        var targetInstance = string.IsNullOrWhiteSpace(instanceId)
            ? ContentInstanceIds.Single
            : instanceId.Trim();
        var next = selections.Count == 0
            ? null
            : $"rl content install "
                + string.Join(' ', selections.Select(SelectionToken))
                + $" --game {pack.EcosystemId} --instance {targetInstance} "
                + "--allow-download --yes";
        return new RecipeResolution(
            new ContentResolution(conflicts.Count == 0, packages, next)
            {
                Conflicts = conflicts,
                Warnings = warnings,
            },
            pins);
    }

    private static void AddCycleConflicts(
        GamePack pack,
        PackageResolution resolution,
        string prefix,
        ICollection<ContentConflict> conflicts,
        ISet<string> seenConflicts)
    {
        var versions = new Dictionary<string, PackageVersion>(StringComparer.OrdinalIgnoreCase);
        foreach (var version in resolution.Versions)
        {
            if (IsLoader(pack, version.Namespace, version.Name))
                continue;
            versions[version.Key] = version;
        }
        if (versions.Count == 0)
            return;
        var edges = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, version) in versions)
        {
            var targets = new List<string>();
            foreach (var dependency in version.Dependencies)
            {
                if (dependency.Namespace is null
                    || dependency.Name is null
                    || IsLoader(pack, dependency.Namespace, dependency.Name)
                    || dependency.Key is not { } dependencyKey
                    || !versions.ContainsKey(dependencyKey))
                {
                    continue;
                }
                targets.Add(dependencyKey);
            }
            edges[key] = targets
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(target => target, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }

        var state = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var stack = new List<string>();
        foreach (var key in versions.Keys.OrderBy(
                     item => item,
                     StringComparer.OrdinalIgnoreCase))
        {
            Visit(key);
        }

        void Visit(string key)
        {
            if (state.TryGetValue(key, out var existing))
            {
                if (existing != 1)
                    return;
                var start = stack.FindIndex(item => string.Equals(
                    item, key, StringComparison.OrdinalIgnoreCase));
                if (start < 0)
                    return;
                var cycle = stack.Skip(start).ToArray();
                if (cycle.Length == 0)
                    return;
                var path = string.Join(
                    " -> ",
                    cycle.Append(cycle[0]).Select(member => versions.TryGetValue(member, out var entry)
                        ? entry.Key
                        : member));
                foreach (var member in cycle)
                {
                    if (!versions.TryGetValue(member, out var version)
                        || !seenConflicts.Add($"{version.Key}:cycle"))
                    {
                        continue;
                    }
                    conflicts.Add(new ContentConflict(
                        $"{prefix}{version.Namespace}/{version.Name}",
                        RecipeConflictKinds.Cycle,
                        $"Dependency cycle: {path}. Remove one of the selected packages or choose "
                        + "versions that do not require the cycle."));
                }
                return;
            }
            state[key] = 1;
            stack.Add(key);
            if (edges.TryGetValue(key, out var next))
            {
                foreach (var target in next)
                    Visit(target);
            }
            stack.RemoveAt(stack.Count - 1);
            state[key] = 2;
        }
    }

    private static RecipeResolution EmptyResolution(
        IReadOnlyList<ContentConflict> conflicts,
        IReadOnlyList<string> warnings) =>
        new(
            new ContentResolution(false, [])
            {
                Conflicts = conflicts,
                Warnings = warnings,
            },
            []);

    private static bool IsPolicy(string policy) =>
        string.Equals(policy, ContentVersionPolicies.Exact, StringComparison.Ordinal)
        || string.Equals(policy, ContentVersionPolicies.Latest, StringComparison.Ordinal)
        || string.Equals(policy, ContentVersionPolicies.LatestCompatible, StringComparison.Ordinal);

    private static bool TrySelection(
        ContentSelection? selection,
        string policy,
        PackageSourceDescriptor descriptor,
        out string token,
        out string key,
        out string? version,
        out ContentConflict? conflict)
    {
        token = string.Empty;
        key = string.Empty;
        version = null;
        conflict = null;
        if (selection is null)
        {
            conflict = new ContentConflict(
                string.Empty, RecipeConflictKinds.InvalidPackage, "A content selection is null.");
            return false;
        }

        var prefix = descriptor.PackageIdPrefix;
        if (!selection.PackageId.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            conflict = new ContentConflict(
                selection.PackageId,
                RecipeConflictKinds.InvalidPackage,
                $"'{selection.PackageId}' must start with '{prefix}' like "
                + $"'{prefix}Author/Mod'.");
            return false;
        }

        var raw = selection.PackageId[prefix.Length..].Trim();
        if (!PackageSpec.TryParse(raw, out var spec))
        {
            conflict = new ContentConflict(
                selection.PackageId,
                RecipeConflictKinds.InvalidPackage,
                $"'{selection.PackageId}' does not name a {descriptor.Kind} package.");
            return false;
        }
        if (selection.Version is { Length: > 0 } explicitVersion
            && spec.Version is { } specVersion
            && !string.Equals(specVersion, explicitVersion, StringComparison.Ordinal))
        {
            conflict = new ContentConflict(
                selection.PackageId,
                RecipeConflictKinds.Version,
                $"'{selection.PackageId}' carries both @{specVersion} and @{explicitVersion}.");
            return false;
        }

        version = selection.Version is { Length: > 0 } chosen ? chosen : spec.Version;
        if (string.Equals(policy, ContentVersionPolicies.Exact, StringComparison.Ordinal)
            && version is null)
        {
            conflict = new ContentConflict(
                selection.PackageId,
                RecipeConflictKinds.MissingVersion,
                $"The exact policy needs a version for '{selection.PackageId}'.");
            return false;
        }

        var candidate = spec.Key + (version is null ? string.Empty : "@" + version);
        if (!PackageSpec.TryParse(candidate, out _))
        {
            conflict = new ContentConflict(
                selection.PackageId,
                RecipeConflictKinds.InvalidPackage,
                $"'{selection.PackageId}' has an invalid version '{version}'.");
            return false;
        }
        key = spec.Key;
        token = candidate;
        return true;
    }

    private static string SelectionToken(ContentSelection selection) =>
        selection.Version is { Length: > 0 } version
        && !selection.PackageId.Contains('@', StringComparison.Ordinal)
            ? $"{selection.PackageId}@{version}"
            : selection.PackageId;

    internal static ContentPackage ToContentPackage(
        PackageVersion version,
        PackageSourceDescriptor descriptor,
        ICollection<string>? warnings = null)
    {
        ArgumentNullException.ThrowIfNull(version);
        ArgumentNullException.ThrowIfNull(descriptor);
        var dependencies = new List<ContentPackageDependency>();
        foreach (var dependency in version.Dependencies)
        {
            if (dependency.Namespace is null || dependency.Name is null)
            {
                warnings?.Add(
                    $"{version.Key} names a dependency this launcher cannot parse: "
                    + dependency.Specification);
                continue;
            }
            dependencies.Add(new ContentPackageDependency(
                $"{descriptor.PackageIdPrefix}{dependency.Namespace}/{dependency.Name}",
                dependency.Version,
                Required: true)
            {
                Kind = "required",
                VersionRange = dependency.Version,
            });
        }

        return new ContentPackage(
            $"{descriptor.PackageIdPrefix}{version.Namespace}/{version.Name}",
            version.FullName,
            ContentKinds.Mod,
            version.Version,
            descriptor.Kind,
            version.Description)
        {
            Dependencies = dependencies,
            Facts = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["namespace"] = version.Namespace,
                ["name"] = version.Name,
                ["fullName"] = version.FullName,
            },
        };
    }

    public Task<RecipePackageChange> UpdateAsync(
        GamePack pack,
        IReadOnlyList<string> tokens,
        bool all,
        CancellationToken ct) =>
        UpdateAsync(pack, profileName: null, tokens, all, ct);

    /// <summary>Updates packages in one named profile, or the active profile when
    /// <paramref name="profileName"/> is null.</summary>
    public Task<RecipePackageChange> UpdateAsync(
        GamePack pack,
        string? profileName,
        IReadOnlyList<string> tokens,
        bool all,
        CancellationToken ct) =>
        GuardAsync(() => UpdateCoreAsync(pack, profileName, tokens, all, ct));

    public Task<RecipePackageChange> SetEnabledAsync(
        GamePack pack,
        IReadOnlyList<string> tokens,
        bool enabled,
        bool force,
        CancellationToken ct) =>
        GuardAsync(() => SetEnabledCoreAsync(pack, profileName: null, tokens, enabled, force, ct));

    /// <summary>Enables or disables packages in one named profile.</summary>
    public Task<RecipePackageChange> SetEnabledAsync(
        GamePack pack,
        string profileName,
        IReadOnlyList<string> tokens,
        bool enabled,
        bool force,
        CancellationToken ct) =>
        GuardAsync(() => SetEnabledCoreAsync(pack, profileName, tokens, enabled, force, ct));

    public Task<RecipePackageChange> ApplyExactAsync(
        GamePack pack,
        string profileName,
        IReadOnlyList<RecipePackagePin> packages,
        bool replace,
        CancellationToken ct,
        IReadOnlyDictionary<string, string>? choices = null,
        IReadOnlySet<string>? retainOnly = null,
        Action<IReadOnlyDictionary<string, IReadOnlyList<PackageFile>>>? verify = null) =>
        GuardAsync(() => ApplyExactCoreAsync(
            pack, profileName, packages, replace, providedClient: null, choices, ct,
            retainOnly, verify));

    private async Task<RecipePackageChange> UpdateCoreAsync(
        GamePack pack,
        string? profileName,
        IReadOnlyList<string> tokens,
        bool all,
        CancellationToken ct)
    {
        var context = _runtime.InspectContext(pack, ct);
        if (context.Status.Running)
            return RecipePackageChange.Failed(
                RecipePackageCodes.GameRunning,
                $"{pack.DisplayName} is running. Close the game before updating mods.");
        var profiles = context.Profiles;
        var targetName = profileName ?? profiles.ActiveName;
        if (targetName is null)
            return RecipePackageChange.Failed(
                RecipePackageCodes.ProfileMissing,
                $"No profile is active for '{pack.Id}'. Create or select one first.");
        if (profileName is not null
            && !profiles.List().Any(profile => string.Equals(
                profile.Name,
                profileName,
                StringComparison.Ordinal)))
        {
            return RecipePackageChange.Failed(
                RecipePackageCodes.ProfileMissing,
                $"Profile '{profileName}' does not exist for '{pack.Id}'.");
        }
        var document = profiles.Read(targetName);
        var recorded = document.Packages
            .Where(package => !IsLoader(pack, package.Namespace, package.Name))
            .ToArray();
        var selected = new List<InstalledPackage>();
        var unmatched = new List<string>();
        if (all)
        {
            selected.AddRange(recorded);
        }
        else
        {
            foreach (var token in tokens)
            {
                var matches = recorded
                    .Where(package => Matches(package, token))
                    .ToArray();
                if (matches.Length == 0)
                {
                    if (!unmatched.Contains(token, StringComparer.OrdinalIgnoreCase))
                        unmatched.Add(token);
                    continue;
                }
                if (matches.Length > 1)
                {
                    return RecipePackageChange.Failed(
                        RecipePackageCodes.PackageConflict,
                        $"'{token}' matches more than one installed package: "
                        + string.Join(", ", matches.Select(package => package.Key))
                        + ". Use Namespace/Name.");
                }
                if (!selected.Contains(matches[0]))
                    selected.Add(matches[0]);
            }
            if (unmatched.Count > 0)
            {
                return RecipePackageChange.Failed(
                    RecipePackageCodes.PackageMissing,
                    $"Not installed in '{targetName}': {string.Join(", ", unmatched)}.");
            }
        }
        if (selected.Count == 0)
        {
            return new RecipePackageChange(
                true, null, "No installed packages were named.", [], []);
        }

        var client = _sources(pack);
        using var lease = client as IDisposable;
        var warnings = new List<string>();
        var latestPins = new List<RecipePackagePin>();
        foreach (var current in selected.OrderBy(
            package => package.Key,
            StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            var latest = await client.GetLatestAsync(
                current.Namespace, current.Name, ct).ConfigureAwait(false);
            var order = CompareVersions(latest.Version, current.Version);
            if (order < 0)
            {
                warnings.Add(
                    $"{current.Key}: latest {latest.Version} is older than installed "
                    + $"{current.Version}; keeping {current.Version}.");
                continue;
            }
            if (order == 0)
                continue;
            latestPins.Add(new RecipePackagePin(
                latest.Namespace,
                latest.Name,
                latest.Version,
                current.Enabled));
        }
        if (latestPins.Count == 0)
        {
            return new RecipePackageChange(
                true, null, "Everything is up to date.", [], warnings);
        }

        var prefix = _runtime.SourceDescriptor(pack)?.PackageIdPrefix ?? string.Empty;
        var resolution = await ResolveCoreAsync(
                pack,
                latestPins.Select(pin => new ContentSelection(
                    $"{prefix}{pin.Namespace}/{pin.Name}",
                    pin.Version,
                    pin.Enabled)).ToArray(),
                ContentVersionPolicies.Exact,
                client,
                profileName is null
                    ? ContentInstanceIds.Single
                    : RecipeContent.CanonicalInstanceId(pack, targetName),
                ct)
            .ConfigureAwait(false);
        warnings.AddRange(resolution.Resolution.Warnings);
        if (!resolution.Resolution.CanApply)
        {
            var conflict = resolution.Resolution.Conflicts.FirstOrDefault();
            var code = conflict?.Kind switch
            {
                "incompatible" => RecipePackageCodes.LoaderRequirement,
                "provider" => RecipePackageCodes.Source,
                "missing" => RecipePackageCodes.PackageMissing,
                _ => RecipePackageCodes.PackageConflict,
            };
            return RecipePackageChange.Failed(
                code,
                conflict?.Message ?? "The update closure has a conflict.");
        }

        // Keep a dependency the person deliberately disabled disabled; a new dependency starts
        // enabled because the package that requires it starts enabled. Replay each existing
        // package's own answers, never one package's answers for the whole update.
        var existing = document.Packages.ToDictionary(
            package => package.Key, StringComparer.OrdinalIgnoreCase);
        var pins = resolution.Pins
            .Select(pin => existing.TryGetValue(
                    $"{pin.Namespace}/{pin.Name}", out var current)
                ? pin with
                {
                    Enabled = current.Enabled,
                    Choices = current.InstallChoices,
                    InstallPlanHash = current.InstallPlanHash,
                    Priority = current.Priority,
                }
                : pin)
            .ToArray();
        var applied = await ApplyExactCoreAsync(
                pack, targetName, pins, replace: false, client, choices: null, ct)
            .ConfigureAwait(false);
        if (!applied.Succeeded)
        {
            return applied with
            {
                Warnings = applied.Warnings.Concat(warnings).ToArray(),
            };
        }
        return new RecipePackageChange(
            true,
            null,
            $"Updated {applied.Packages.Count} package(s) in '{targetName}'.",
            applied.Packages,
            applied.Warnings.Concat(warnings).ToArray());
    }

    private Task<RecipePackageChange> SetEnabledCoreAsync(
        GamePack pack,
        string? profileName,
        IReadOnlyList<string> tokens,
        bool enabled,
        bool force,
        CancellationToken ct)
    {
        if (tokens.Count == 0)
        {
            return Task.FromResult(RecipePackageChange.Failed(
                RecipePackageCodes.Argument, "Name at least one package."));
        }
        var context = _runtime.InspectContext(pack, ct);
        if (context.Status.Running)
            return Task.FromResult(RecipePackageChange.Failed(
                RecipePackageCodes.GameRunning,
                $"{pack.DisplayName} is running. Close the game before changing packages."));
        try
        {
            var result = profileName is null
                ? context.Profiles.SetEnabled(tokens, enabled, force)
                : context.Profiles.SetEnabled(profileName, tokens, enabled, force);
            if (enabled && result.Changed.Count > 0
                && (profileName ?? context.Profiles.ActiveName) is { } targetName)
            {
                try
                {
                    RecipeContent.NormalizeEnabledOrder(pack, context.Profiles, targetName);
                }
                catch (ContentCapabilityException exception)
                {
                    return Task.FromResult(RecipePackageChange.Failed(
                        RecipePackageCodes.PackageConflict, exception.Message));
                }
            }
            var verb = enabled ? "Enabled" : "Disabled";
            return Task.FromResult(new RecipePackageChange(
                true,
                null,
                result.Changed.Count == 0
                    ? $"No package state changed; every named package was already "
                        + $"{(enabled ? "enabled" : "disabled")}."
                    : $"{verb} {result.Changed.Count} package(s).",
                result.Changed,
                result.DisabledDependents.Select(dependent =>
                    $"{dependent} was also disabled because it depends on a named package.").ToArray()));
        }
        catch (InvalidOperationException exception)
        {
            return Task.FromResult(RecipePackageChange.Failed(
                RecipePackageCodes.PackageConflict, exception.Message));
        }
        catch (FileNotFoundException exception)
        {
            return Task.FromResult(RecipePackageChange.Failed(
                RecipePackageCodes.PackageMissing, exception.Message));
        }
    }

    private async Task<RecipePackageChange> ApplyExactCoreAsync(
        GamePack pack,
        string profileName,
        IReadOnlyList<RecipePackagePin> packages,
        bool replace,
        IPackageSource? providedClient,
        IReadOnlyDictionary<string, string>? choices,
        CancellationToken ct,
        IReadOnlySet<string>? retainOnly = null,
        Action<IReadOnlyDictionary<string, IReadOnlyList<PackageFile>>>? verify = null)
    {
        if (string.IsNullOrWhiteSpace(profileName))
        {
            return RecipePackageChange.Failed(
                RecipePackageCodes.Argument, "Name a profile.");
        }
        var context = _runtime.InspectContext(pack, ct);
        if (context.Status.Running)
            return RecipePackageChange.Failed(
                RecipePackageCodes.GameRunning,
                $"{pack.DisplayName} is running. Close the game before applying packages.");
        var profiles = context.Profiles;
        if (profiles.List().All(profile => !string.Equals(
            profile.Name, profileName, StringComparison.Ordinal)))
        {
            profiles.Create(profileName);
        }
        var document = profiles.Read(profileName);
        var pins = new Dictionary<string, RecipePackagePin>(StringComparer.OrdinalIgnoreCase);
        foreach (var pin in packages)
        {
            if (string.IsNullOrWhiteSpace(pin.Namespace)
                || string.IsNullOrWhiteSpace(pin.Name)
                || string.IsNullOrWhiteSpace(pin.Version))
            {
                return RecipePackageChange.Failed(
                    RecipePackageCodes.Argument,
                    "Every exact package needs a namespace, a name and a version.");
            }
            var key = $"{pin.Namespace}/{pin.Name}";
            if (pins.TryGetValue(key, out var existing)
                && !string.Equals(existing.Version, pin.Version, StringComparison.Ordinal))
            {
                return RecipePackageChange.Failed(
                    RecipePackageCodes.PackageConflict,
                    $"{key} is pinned at both {existing.Version} and {pin.Version}.");
            }
            pins[key] = pin;
        }

        var client = providedClient ?? _sources(pack);
        using var lease = providedClient is null ? client as IDisposable : null;
        var family = _runtime.LoaderFamily(pack);
        if (family is null)
        {
            return RecipePackageChange.Failed(
                RecipePackageCodes.Provider,
                $"Pack '{pack.Id}' names loader primitive '{pack.Loader.Primitive}', but no "
                + "loader-family provider is registered for it.");
        }
        var warnings = new List<string>();
        var inventory = BuildInstalledFileInventory(context.Layout, document);
        var prepared = new List<(InstalledPackage Package, IReadOnlyList<PackageFile> Files)>();
        foreach (var pin in pins.Values.OrderBy(
            pin => pin.Namespace + "/" + pin.Name,
            StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            if (IsLoader(pack, pin.Namespace, pin.Name))
            {
                warnings.Add(
                    $"Skipped loader package {pin.Namespace}/{pin.Name}@{pin.Version}; "
                    + "the pack installs its loader separately.");
                continue;
            }
            var version = await client.GetVersionAsync(
                pin.Namespace, pin.Name, pin.Version, ct).ConfigureAwait(false);
            if (!string.Equals(version.Version, pin.Version, StringComparison.Ordinal))
            {
                return RecipePackageChange.Failed(
                    RecipePackageCodes.PackageVersion,
                    $"The package source returned {version.FullVersion} for "
                    + $"{pin.Namespace}/{pin.Name}@{pin.Version}.");
            }
            var download = await client.DownloadAsync(version, ct).ConfigureAwait(false);
            var effectiveChoices = pin.Choices.Count > 0
                ? ParseChoiceLines(pin.Choices)
                : choices;
            var installPlan = PlanPackage(
                family,
                download.Bytes,
                version,
                pack.Profile.Variant,
                effectiveChoices,
                warnings,
                inventory);
            if (installPlan.NeedsChoice)
            {
                return RecipePackageChange.Failed(
                    RecipePackageCodes.InstallPlan,
                    $"{version.Key} {version.Version} needs explicit install choices: "
                    + ChoiceDescription(installPlan.Choices));
            }
            var files = installPlan.Files;
            if (files.Count == 0)
            {
                warnings.Add($"{version.Key} {version.Version} contained no installable files.");
                continue;
            }
            var owned = files
                .Select(file => new ManagedFile(file.Path, AtomicFile.Sha256(file.Content)))
                .ToArray();
            prepared.Add((new InstalledPackage(
                version.Namespace,
                version.Name,
                version.Version,
                version.Dependencies
                    .Select(dependency => dependency.Specification)
                    .ToArray(),
                pin.Enabled,
                owned)
            {
                InstallRule = installPlan.RuleId,
                ModType = installPlan.ModType,
                InstallChoices = ChoiceLines(effectiveChoices),
                InstallPlanHash = installPlan.PlanHash,
                Priority = pin.Priority,
            }, files));
        }
        // Downloads can take time; reconcile the retention and load order against the profile
        // as it is now so concurrent edits to other roots are preserved.
        document = profiles.Read(profileName);
        var pinnedKeys = prepared
            .Select(item => item.Package.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        InstalledPackage[] retained = retainOnly is not null
            ? document.Packages
                .Where(package => !pinnedKeys.Contains(package.Key)
                    && retainOnly.Contains(package.Key))
                .ToArray()
            : replace
                ? []
                : document.Packages
                    .Where(package => !pinnedKeys.Contains(package.Key))
                    .ToArray();
        var available = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in prepared)
            available[item.Package.Key] = item.Package.Version;
        foreach (var package in retained)
            available[package.Key] = package.Version;
        foreach (var (package, _) in prepared)
        {
            foreach (var dependencyText in package.Dependencies)
            {
                var dependency = PackageDependency.Parse(dependencyText);
                if (dependency.Namespace is null || dependency.Name is null)
                {
                    warnings.Add(
                        $"{package.Key} names a dependency this launcher cannot parse: "
                        + dependencyText);
                    continue;
                }
                if (IsLoader(pack, dependency.Namespace, dependency.Name))
                {
                    if (dependency.Version is { } requiredVersion
                        && !string.Equals(
                            requiredVersion,
                            pack.Loader.Package.Version,
                            StringComparison.Ordinal))
                    {
                        return RecipePackageChange.Failed(
                            RecipePackageCodes.LoaderRequirement,
                            $"{package.Key} requires loader {dependency.Key}@{requiredVersion}, "
                            + $"but pack '{pack.Id}' pins "
                            + $"{pack.Loader.Package.Owner}/{pack.Loader.Package.Name}"
                            + $"@{pack.Loader.Package.Version}.");
                    }
                    continue;
                }
                if (!available.TryGetValue(dependency.Key!, out var actualVersion))
                {
                    return RecipePackageChange.Failed(
                        RecipePackageCodes.PackageMissing,
                        $"{package.Key} requires {dependency.Key}"
                        + (dependency.Version is null ? string.Empty : "@" + dependency.Version)
                        + $", which is not in '{profileName}'. Add that exact package to the "
                        + "profile first.");
                }
                if (dependency.Version is { } required
                    && !string.Equals(actualVersion, required, StringComparison.Ordinal))
                {
                    return RecipePackageChange.Failed(
                        RecipePackageCodes.PackageConflict,
                        $"{package.Key} requires {dependency.Key}@{required}, but "
                        + $"'{profileName}' has {actualVersion}. Resolve the version conflict "
                        + "before applying.");
                }
            }
        }
        var nextPackages = retained
            .Concat(prepared.Select(item => item.Package))
            .OrderBy(package => package.Key, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var pending = prepared.ToDictionary(
            item => item.Package.Key,
            item => item.Files,
            StringComparer.OrdinalIgnoreCase);
        verify?.Invoke(pending);
        var plan = PlanProfileFiles(
            profileName,
            context.Layout,
            document,
            nextPackages,
            pending,
            family.ConfigRoots);
        var writes = new List<ProfileFileWrite>(plan.Writes)
        {
            new(
                $"profiles/{profileName}/profile.json",
                JsonSerializer.SerializeToUtf8Bytes(plan.Document, AtomicFile.JsonOptions)),
        };
        await profiles.ApplyAsync(
            new ProfileChange(profileName, writes, plan.Deletes), ct)
            .ConfigureAwait(false);
        return new RecipePackageChange(
            true,
            null,
            $"Applied {prepared.Count} package(s) to '{profileName}'.",
            prepared.Select(item => item.Package.Key).ToArray(),
            warnings);
    }

    /// <summary>Resolves the next package set into winner and shadow writes without touching the
    /// filesystem. An existing config target is left in place, so a user edit survives an update.</summary>
    internal static ProfileFileMaterialization PlanProfileFiles(
        string profileName,
        LoaderLayout layout,
        ProfileDocument previous,
        IReadOnlyList<InstalledPackage> packages,
        IReadOnlyDictionary<string, IReadOnlyList<PackageFile>> pending,
        IReadOnlyList<string> configRoots)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(packages);
        ArgumentNullException.ThrowIfNull(pending);
        var next = new ProfileDocument(packages) { Name = profileName };
        next = next with
        {
            LoadOrder = NormalizeDependencyOrder(
                next,
                ProfileOrder.Reconcile(next, previous.LoadOrder)),
        };
        var pendingFiles = new Dictionary<(string PackageKey, string Path), byte[]>();
        var preserveTargets = new HashSet<(string PackageKey, string Path)>();
        foreach (var (key, files) in pending)
        {
            foreach (var file in files)
            {
                pendingFiles[(key, file.Path)] = file.Content;
                var target = Path.Combine(layout.ProfileRoot(profileName), file.Path);
                if (IsConfig(configRoots, file.Path) && File.Exists(target))
                    preserveTargets.Add((key, file.Path));
            }
        }
        return ProfileMaterializer.Materialize(
            profileName,
            layout,
            next,
            previous,
            pendingFiles,
            preserveTargets: preserveTargets);
    }

    /// <summary>Keeps the reconciled order when it already places dependencies before their
    /// dependents; otherwise stores a deterministic dependency-first order without inventing an
    /// explicit order for profiles that never needed one. A cycle is left for conflicts to report.</summary>
    private static IReadOnlyList<string> NormalizeDependencyOrder(
        ProfileDocument document,
        IReadOnlyList<string> reconciled)
    {
        var enabled = document.Packages
            .Where(package => package.Enabled)
            .ToDictionary(package => package.Key, StringComparer.OrdinalIgnoreCase);
        if (enabled.Count < 2)
            return reconciled;
        var withOrder = document with { LoadOrder = reconciled };
        var current = new List<string>(enabled.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in ProfileOrder.Effective(withOrder))
        {
            if (enabled.TryGetValue(key, out var package) && seen.Add(package.Key))
                current.Add(package.Key);
        }
        foreach (var package in enabled.Values.OrderBy(
                     package => package.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (seen.Add(package.Key))
                current.Add(package.Key);
        }
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var order = new List<string>(enabled.Count);
        bool Visit(string key)
        {
            var package = enabled[key];
            if (visited.Contains(package.Key))
                return true;
            if (!visiting.Add(package.Key))
                return false;
            foreach (var text in package.Dependencies)
            {
                var dependency = PackageDependency.Parse(text);
                if (dependency.Key is { } dependencyKey
                    && enabled.TryGetValue(dependencyKey, out var target)
                    && !Visit(target.Key))
                {
                    return false;
                }
            }
            visiting.Remove(package.Key);
            visited.Add(package.Key);
            order.Add(package.Key);
            return true;
        }
        foreach (var key in current)
        {
            if (!Visit(key))
                return reconciled;
        }
        return order.SequenceEqual(current, StringComparer.OrdinalIgnoreCase)
            ? reconciled
            : order;
    }

    internal static LoaderInstallPlan PlanPackage(
        LoaderFamily family,
        byte[] bytes,
        PackageVersion version,
        string variant,
        IReadOnlyDictionary<string, string>? choices,
        ICollection<string> warnings,
        IInstalledFileInventory? inventory = null)
    {
        ArgumentNullException.ThrowIfNull(family);
        ArgumentNullException.ThrowIfNull(bytes);
        ArgumentNullException.ThrowIfNull(version);
        try
        {
            return family.PlanInstall(
                bytes,
                version.Namespace,
                version.Name,
                version.Version,
                variant,
                choices,
                warnings,
                inventory);
        }
        catch (LoaderInstallPlanException exception)
        {
            throw new InvalidOperationException(exception.Message, exception);
        }
    }

    /// <summary>Builds the read-only inventory a FOMOD file dependency sees: the current profile
    /// document's installed paths (active by enabled state) plus the current game tree. An absent
    /// game directory contributes no paths; dependency evaluation only reports paths it observed.</summary>
    private static IInstalledFileInventory BuildInstalledFileInventory(
        LoaderLayout layout,
        ProfileDocument document)
    {
        var states = new Dictionary<string, InstalledFileState>(StringComparer.Ordinal);
        foreach (var package in document.Packages)
        {
            var state = package.Enabled
                ? InstalledFileState.Active
                : InstalledFileState.Inactive;
            foreach (var file in package.Files)
            {
                if (file is null || string.IsNullOrWhiteSpace(file.Path))
                    continue;
                if (!states.TryGetValue(file.Path, out var existing) || state > existing)
                    states[file.Path] = state;
            }
        }
        return new ProfileGameTreeInventory(layout, states);
    }

    private sealed class ProfileGameTreeInventory(
        LoaderLayout layout,
        IReadOnlyDictionary<string, InstalledFileState> profileStates)
        : IInstalledFileInventory
    {
        private readonly string? _gameDirectory =
            string.IsNullOrWhiteSpace(layout.GameDirectory) ? null : layout.GameDirectory;

        private bool GameTreeObserved =>
            _gameDirectory is not null && Directory.Exists(_gameDirectory);

        public InstalledFileState State(string relativePath)
        {
            ArgumentNullException.ThrowIfNull(relativePath);
            if (profileStates.TryGetValue(relativePath, out var profileState))
            {
                if (profileState == InstalledFileState.Active || GameFileExists(relativePath))
                    return InstalledFileState.Active;
                return profileState;
            }
            if (!GameTreeObserved)
                return InstalledFileState.Unknown;
            return GameFileExists(relativePath)
                ? InstalledFileState.Active
                : InstalledFileState.Missing;
        }

        private bool GameFileExists(string relativePath)
        {
            if (_gameDirectory is null || !PathSafety.TryRelative(relativePath, out var normalized))
                return false;
            try
            {
                return File.Exists(PathSafety.CombineWithin(_gameDirectory, normalized));
            }
            catch (Exception exception) when (exception is PathSafetyException
                or IOException or UnauthorizedAccessException or ArgumentException
                or NotSupportedException)
            {
                return false;
            }
        }
    }

    private static IReadOnlyDictionary<string, string>? ParseChoiceLines(
        IReadOnlyList<string> lines)
    {
        var choices = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in lines)
        {
            var parts = line.Split('=', 2);
            if (parts.Length == 2 && parts[0].Length > 0 && parts[1].Length > 0)
                choices[parts[0]] = parts[1];
        }
        return choices.Count == 0 ? null : choices;
    }

    internal static IReadOnlyList<string> ChoiceLines(
        IReadOnlyDictionary<string, string>? choices) =>
        choices is null || choices.Count == 0
            ? []
            : choices
                .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => $"{pair.Key}={pair.Value}")
                .ToArray();

    internal static string ChoiceDescription(IReadOnlyList<InstallChoiceGroup> groups) =>
        string.Join(
            ", ",
            groups.Select(group =>
                $"{group.Id} [{(group.Multiple ? "multiple" : "one")}: "
                + string.Join("|", group.Options.Select(option => option.Id))
                + "]"));

    private static async Task<RecipePackageChange> GuardAsync(
        Func<Task<RecipePackageChange>> action)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (IsPackageFailure(exception))
        {
            return RecipePackageChange.Failed(CodeFor(exception), exception.Message);
        }
    }

    private static bool IsPackageFailure(Exception exception) =>
        exception is PackageSourceException
            or IOException
            or InvalidDataException
            or InvalidOperationException
            or UnauthorizedAccessException
            or PathSafetyException;

    internal static string CodeFor(Exception exception) => exception switch
    {
        PackageVerificationException verification => verification.Code,
        PackageNotFoundException => RecipePackageCodes.SourceNotFound,
        PackageRateLimitedException => RecipePackageCodes.SourceRateLimited,
        PackageNetworkException => RecipePackageCodes.SourceNetwork,
        PackageSourceException => RecipePackageCodes.Source,
        InvalidDataException => RecipePackageCodes.PackageArchive,
        UnauthorizedAccessException or PathSafetyException => RecipePackageCodes.WriteRefused,
        IOException => RecipePackageCodes.WriteRefused,
        InvalidOperationException => RecipePackageCodes.Refused,
        _ => RecipePackageCodes.Refused,
    };

    private static bool IsConfig(IReadOnlyList<string> roots, string path) =>
        roots.Any(root => path.StartsWith(root + "/", StringComparison.Ordinal));

    internal static bool IsLoader(GamePack pack, string @namespace, string name) =>
        string.Equals(
            @namespace, pack.Loader.Package.Owner, StringComparison.OrdinalIgnoreCase)
        && string.Equals(name, pack.Loader.Package.Name, StringComparison.OrdinalIgnoreCase);

    private static bool Matches(InstalledPackage package, string token)
    {
        var value = token.Trim();
        if (value.Length == 0)
            return false;
        return string.Equals(package.Key, value, StringComparison.OrdinalIgnoreCase)
            || string.Equals(package.FullName, value, StringComparison.OrdinalIgnoreCase)
            || string.Equals(package.Name, value, StringComparison.OrdinalIgnoreCase)
            || string.Equals(
                package.FullVersion, value, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Compares the semantic versions a package source uses: three numeric components and an
    /// optional pre-release. It is the pack-catalog ordering, repeated here because a package
    /// version may contain identifiers the pack schema does not admit.</summary>
    internal static int CompareVersions(string left, string right)
    {
        var leftDash = left.IndexOf('-', StringComparison.Ordinal);
        var rightDash = right.IndexOf('-', StringComparison.Ordinal);
        var leftCore = (leftDash < 0 ? left : left[..leftDash]).Split('.');
        var rightCore = (rightDash < 0 ? right : right[..rightDash]).Split('.');
        for (var index = 0; index < Math.Min(leftCore.Length, rightCore.Length); index++)
        {
            var order = CompareNumeric(leftCore[index], rightCore[index]);
            if (order != 0)
                return order;
        }
        if (leftCore.Length != rightCore.Length)
            return leftCore.Length.CompareTo(rightCore.Length);
        if (leftDash < 0 || rightDash < 0)
            return leftDash < 0 && rightDash < 0 ? 0 : leftDash < 0 ? 1 : -1;
        var leftPre = left[(leftDash + 1)..].Split('.');
        var rightPre = right[(rightDash + 1)..].Split('.');
        for (var index = 0; index < Math.Min(leftPre.Length, rightPre.Length); index++)
        {
            var leftNumeric = IsNumeric(leftPre[index]);
            var rightNumeric = IsNumeric(rightPre[index]);
            int order;
            if (leftNumeric && rightNumeric)
                order = CompareNumeric(leftPre[index], rightPre[index]);
            else if (leftNumeric != rightNumeric)
                order = leftNumeric ? -1 : 1;
            else
                order = string.CompareOrdinal(leftPre[index], rightPre[index]);
            if (order != 0)
                return Math.Sign(order);
        }
        return leftPre.Length.CompareTo(rightPre.Length);
    }

    private static bool IsNumeric(string value) =>
        value.Length > 0 && value.All(char.IsAsciiDigit);

    private static int CompareNumeric(string left, string right)
    {
        var leftTrimmed = left.TrimStart('0');
        var rightTrimmed = right.TrimStart('0');
        if (leftTrimmed.Length != rightTrimmed.Length)
            return leftTrimmed.Length.CompareTo(rightTrimmed.Length);
        return Math.Sign(string.CompareOrdinal(leftTrimmed, rightTrimmed));
    }
}

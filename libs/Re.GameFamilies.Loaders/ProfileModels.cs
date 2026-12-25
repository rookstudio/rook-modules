using Re.GameKit;

namespace Re.GameFamilies.Loaders;

/// <summary>One file a package owns inside its profile, relative to the profile root.</summary>
/// <param name="Path">Forward-slash path relative to the profile root.</param>
/// <param name="Sha256">Lowercase SHA-256 of the bytes this store placed.</param>
public sealed record ManagedFile(string Path, string Sha256)
{
    /// <summary>The profile-relative path of this package's copy when another package owns the
    /// target. Empty when this file is the materialized winner and lives at <see cref="Path"/>.</summary>
    public string ShadowPath { get; init; } = string.Empty;
}

/// <summary>One package recorded in a profile. <see cref="Files"/> is the ownership record removal
/// relies on; a changed file is never deleted.</summary>
/// <param name="Namespace">The package owner.</param>
/// <param name="Name">The package name.</param>
/// <param name="Version">The exact installed version.</param>
/// <param name="Dependencies">Dependency identities from the package metadata.</param>
/// <param name="Enabled">Whether the package is linked into the game.</param>
/// <param name="Files">The files this package owns.</param>
public sealed record InstalledPackage(
    string Namespace,
    string Name,
    string Version,
    IReadOnlyList<string> Dependencies,
    bool Enabled,
    IReadOnlyList<ManagedFile> Files)
{
    /// <summary>The canonical <c>Namespace/Name</c> key.</summary>
    public string Key => $"{Namespace}/{Name}";

    /// <summary>The canonical <c>Namespace-Name</c> full name.</summary>
    public string FullName => $"{Namespace}-{Name}";

    /// <summary>The canonical <c>Namespace-Name-Version</c> identity.</summary>
    public string FullVersion => $"{Namespace}-{Name}-{Version}";

    /// <summary>The provider install rule that produced <see cref="Files"/>, when one was used.</summary>
    public string InstallRule { get; init; } = string.Empty;

    /// <summary>The provider mod type, when the family declares one. It is stable metadata for
    /// surfaces and future deployment routing; it is not a path.</summary>
    public string ModType { get; init; } = string.Empty;

    /// <summary>Explicit headless answers recorded as <c>group=value</c>, sorted and unique, so a
    /// reinstall or a profile archive can replay the same plan.</summary>
    public IReadOnlyList<string> InstallChoices { get; init; } = [];

    /// <summary>The provider plan hash recorded when this package was installed. Empty for a
    /// package installed by a provider that does not compute one.</summary>
    public string InstallPlanHash { get; init; } = string.Empty;

    /// <summary>The materialization priority. A higher value wins a contested target path; ties
    /// are settled by the effective load order, later wins.</summary>
    public int Priority { get; init; }
}

/// <summary>The durable profile document. Only the active profile is linked into the game.</summary>
/// <param name="Packages">Every package recorded in the profile.</param>
public sealed record ProfileDocument(IReadOnlyList<InstalledPackage> Packages)
{
    /// <summary>The schema this build writes. Schema 1 is read and normalized in memory; schema 2
    /// adds explicit load order and per-package install metadata.</summary>
    public int SchemaVersion { get; init; } = 2;

    /// <summary>The profile's directory name.</summary>
    public string Name { get; init; } = ProfileNames.DefaultName;

    /// <summary>User-facing label; renaming never changes the storage key or active marker.</summary>
    public string? DisplayName { get; init; }

    /// <summary>Enabled package keys in the family's load order. Empty means the declaration order
    /// is the default; a non-empty list is complete over every enabled package.</summary>
    public IReadOnlyList<string> LoadOrder { get; init; } = [];
}

/// <summary>Reads and reconciles the profile's explicit order. The helpers keep an order complete
/// over the enabled set after toggles, additions and removals instead of leaving stale keys.</summary>
public static class ProfileOrder
{
    /// <summary>The order a consumer should use: the explicit order followed by any enabled key it
    /// omitted in declaration order. Disabled and unknown keys are ignored.</summary>
    public static IReadOnlyList<string> Effective(ProfileDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var enabled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var package in document.Packages)
        {
            if (package.Enabled)
                enabled.Add(package.Key);
        }
        var order = new List<string>(enabled.Count);
        foreach (var key in document.LoadOrder ?? [])
        {
            if (enabled.Remove(key))
                order.Add(key);
        }
        foreach (var package in document.Packages)
        {
            if (enabled.Remove(package.Key))
                order.Add(package.Key);
        }
        return order;
    }

    /// <summary>Reconciles an explicit order against the current enabled set. Null or empty means
    /// the profile has no explicit order and the declaration order is used.</summary>
    public static IReadOnlyList<string> Reconcile(
        ProfileDocument document,
        IReadOnlyList<string>? requested)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (requested is null || requested.Count == 0)
            return [];
        var enabled = document.Packages
            .Where(package => package.Enabled)
            .Select(package => package.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var order = new List<string>(enabled.Count);
        foreach (var key in requested)
        {
            if (enabled.Remove(key) && seen.Add(key))
                order.Add(key);
        }
        foreach (var package in document.Packages)
        {
            if (enabled.Remove(package.Key) && seen.Add(package.Key))
                order.Add(package.Key);
        }
        return order;
    }
}

/// <summary>The per-path ownership a profile materializes. A contested path has exactly one
/// materialized winner; every other owner keeps its bytes in a shadow path that is never linked
/// into the game.</summary>
public static class ProfileFileOwners
{
    /// <summary>The profile-relative directory every shadow copy lives under.</summary>
    public const string ShadowRoot = ".rook/shadow";

    /// <summary>The profile-relative shadow path for one package's copy of a contested file.</summary>
    /// <param name="package">The package that owns the copy.</param>
    /// <param name="path">The contested target path.</param>
    /// <returns>A normalized path under <see cref="ShadowRoot"/>.</returns>
    public static string ShadowPath(InstalledPackage package, string path)
    {
        ArgumentNullException.ThrowIfNull(package);
        return $"{ShadowRoot}/{package.FullName}/{path}";
    }

    /// <summary>Whether a profile-relative path is a shadow copy.</summary>
    /// <param name="path">The candidate path.</param>
    public static bool IsShadowPath(string path) =>
        path.StartsWith(ShadowRoot + "/", StringComparison.Ordinal);

    /// <summary>Groups every recorded file by its target path in declaration order.</summary>
    /// <param name="document">The profile document.</param>
    public static IReadOnlyDictionary<string, IReadOnlyList<InstalledPackage>> Owners(
        ProfileDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var owners = new Dictionary<string, List<InstalledPackage>>(StringComparer.Ordinal);
        foreach (var package in document.Packages)
        {
            foreach (var file in package.Files)
            {
                if (!owners.TryGetValue(file.Path, out var list))
                    owners[file.Path] = list = [];
                list.Add(package);
            }
        }
        var result = new Dictionary<string, IReadOnlyList<InstalledPackage>>(
            owners.Count,
            StringComparer.Ordinal);
        foreach (var (path, list) in owners)
            result[path] = list;
        return result;
    }

    /// <summary>The materialized winner for every contested path: the highest priority, then the
    /// later effective load order. With <paramref name="enabledOnly"/> false the same rule also
    /// names the owner a disabled path would restore.</summary>
    /// <param name="document">The profile document.</param>
    /// <param name="enabledOnly">Whether only enabled packages may win.</param>
    public static IReadOnlyDictionary<string, InstalledPackage> Winners(
        ProfileDocument document,
        bool enabledOnly = true)
    {
        ArgumentNullException.ThrowIfNull(document);
        var positions = Positions(document);
        var winners = new Dictionary<string, InstalledPackage>(StringComparer.Ordinal);
        foreach (var (path, owners) in Owners(document))
        {
            InstalledPackage? winner = null;
            foreach (var candidate in owners)
            {
                if (enabledOnly && !candidate.Enabled)
                    continue;
                if (winner is null || IsLater(candidate, winner, positions))
                    winner = candidate;
            }
            if (winner is not null)
                winners[path] = winner;
        }
        return winners;
    }

    private static bool IsLater(
        InstalledPackage candidate,
        InstalledPackage current,
        IReadOnlyDictionary<string, int> positions)
    {
        if (candidate.Priority != current.Priority)
            return candidate.Priority > current.Priority;
        return positions[candidate.Key] > positions[current.Key];
    }

    private static IReadOnlyDictionary<string, int> Positions(ProfileDocument document)
    {
        var positions = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in document.LoadOrder ?? [])
        {
            if (!positions.ContainsKey(key)
                && document.Packages.Any(package => string.Equals(
                    package.Key, key, StringComparison.OrdinalIgnoreCase)))
            {
                positions[key] = positions.Count;
            }
        }
        foreach (var package in document.Packages)
        {
            if (!positions.ContainsKey(package.Key))
                positions[package.Key] = positions.Count;
        }
        return positions;
    }
}

/// <summary>A profile listing row, including whether it is linked into the game right now.</summary>
/// <param name="Name">The profile directory name.</param>
/// <param name="Active">Whether the profile is the active one.</param>
/// <param name="Packages">How many packages the profile records.</param>
/// <param name="Enabled">How many of those packages are enabled.</param>
/// <param name="Path">The profile directory.</param>
public sealed record ProfileSummary(
    string Name,
    bool Active,
    int Packages,
    int Enabled,
    string Path)
{
    /// <summary>Label for profile pickers, independent of the directory name.</summary>
    public string DisplayName { get; init; } = Name;
}

/// <summary>A profile operation's typed result.</summary>
/// <param name="Profile">The profile the operation produced.</param>
/// <param name="Previous">The profile that was active before, when known.</param>
/// <param name="Adopted">Files adopted from the game directory, relative to BepInEx.</param>
/// <param name="Warnings">Files kept aside or otherwise not moved.</param>
public sealed record ProfileResult(
    ProfileSummary Profile,
    string? Previous,
    IReadOnlyList<string> Adopted,
    IReadOnlyList<string> Warnings);

/// <summary>The result of enabling or disabling packages.</summary>
/// <param name="Changed">The packages whose enabled flag changed.</param>
/// <param name="DisabledDependents">Dependents disabled to keep the profile consistent.</param>
public sealed record ToggleResult(
    IReadOnlyList<string> Changed,
    IReadOnlyList<string> DisabledDependents);

/// <summary>The result of removing packages, including files deliberately kept.</summary>
/// <param name="Removed">The packages removed from the profile.</param>
/// <param name="DisabledDependents">Dependents disabled or removed by force.</param>
/// <param name="Kept">Owned files that changed and were therefore left in place.</param>
/// <param name="Warnings">Why a file was kept.</param>
public sealed record RemoveResult(
    IReadOnlyList<string> Removed,
    IReadOnlyList<string> DisabledDependents,
    IReadOnlyList<string> Kept,
    IReadOnlyList<string> Warnings);

/// <summary>The default profile name created on first run.</summary>
public static class ProfileNames
{
    /// <summary>The profile every first run starts with.</summary>
    public const string DefaultName = "default";
}

/// <summary>The file effect of one resolved profile materialization.</summary>
/// <param name="Document">The document with each contested file's winner and shadow records.</param>
/// <param name="Writes">The winner and shadow bytes to place.</param>
/// <param name="Deletes">Shadow copies and stale targets the materialization removes.</param>
public sealed record ProfileFileMaterialization(
    ProfileDocument Document,
    IReadOnlyList<ProfileFileWrite> Writes,
    IReadOnlyList<ManagedFile> Deletes);

/// <summary>The durable record of the files a merged profile placed into the game tree. It lets a
/// later activation remove only bytes this profile still owns and never a loader built-in or a
/// user-edited file.</summary>
internal sealed record ProfileMergeManifest(
    int Schema,
    IReadOnlyList<ProfileMergeFile> Files);

/// <summary>One file a merged profile placed into the game.</summary>
internal sealed record ProfileMergeFile(string Path, string Sha256, string Source);

/// <summary>Resolves a profile document into exactly one materialized winner per contested target
/// path. A loser's bytes are written to its shadow path; a winner's bytes are read from its shadow
/// when it has one. Bytes that no owner placed are never deleted or overwritten.</summary>
public static class ProfileMaterializer
{
    /// <summary>Computes the writes, deletes and normalized ownership records for one document.</summary>
    /// <param name="profileName">The profile directory name.</param>
    /// <param name="layout">The layout whose profile root holds the files.</param>
    /// <param name="document">The document to materialize.</param>
    /// <param name="previous">The document currently on disk, used to recognize store-owned
    /// bytes, when known.</param>
    /// <param name="pendingFiles">New bytes supplied by the caller, keyed by package and target
    /// path, that are not on disk yet.</param>
    /// <param name="pendingPaths">Launcher-relative paths already present in the same change;
    /// those are left to the caller's entry.</param>
    /// <param name="preserveTargets">Winning records whose on-disk target must be left untouched,
    /// such as an existing config file.</param>
    public static ProfileFileMaterialization Materialize(
        string profileName,
        LoaderLayout layout,
        ProfileDocument document,
        ProfileDocument? previous,
        IReadOnlyDictionary<(string PackageKey, string Path), byte[]>? pendingFiles = null,
        IReadOnlySet<string>? pendingPaths = null,
        IReadOnlySet<(string PackageKey, string Path)>? preserveTargets = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileName);
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(document);
        var root = layout.ProfileRoot(profileName);
        var writes = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var deletes = new Dictionary<string, ManagedFile>(StringComparer.Ordinal);
        var updated = new Dictionary<string, ManagedFile>(StringComparer.OrdinalIgnoreCase);

        void AddWrite(string relative, byte[] bytes)
        {
            if (pendingPaths?.Contains(relative) ?? false)
                return;
            writes.TryAdd(relative, bytes);
        }

        void AddDelete(string relative, string sha)
        {
            if (pendingPaths?.Contains(relative) ?? false)
                return;
            if (!writes.ContainsKey(relative))
                deletes.TryAdd(relative, new ManagedFile(relative, sha));
        }

        byte[]? ReadFile(string relative)
        {
            var path = PathSafety.CombineWithin(root, relative);
            return File.Exists(path) ? File.ReadAllBytes(path) : null;
        }

        string? HashFile(string relative)
        {
            var path = PathSafety.CombineWithin(root, relative);
            return File.Exists(path) ? AtomicFile.Sha256File(path) : null;
        }

        static string UpdateKey(InstalledPackage package, string path) =>
            package.Key + "\u0000" + path;

        static string Target(string name, string relative) => $"profiles/{name}/{relative}";

        var previousTargets = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        if (previous is not null)
        {
            foreach (var package in previous.Packages)
            {
                foreach (var file in package.Files)
                {
                    if (!previousTargets.TryGetValue(file.Path, out var hashes))
                    {
                        previousTargets[file.Path] = hashes =
                            new HashSet<string>(StringComparer.Ordinal);
                    }
                    hashes.Add(file.Sha256);
                }
            }
        }
        var previousWinners = previous is null
            ? new Dictionary<string, InstalledPackage>(StringComparer.Ordinal)
            : ProfileFileOwners.Winners(previous, enabledOnly: true);
        var owners = ProfileFileOwners.Owners(document);
        var winners = ProfileFileOwners.Winners(document, enabledOnly: true);
        var recordWinners = ProfileFileOwners.Winners(document, enabledOnly: false);

        foreach (var (path, group) in owners)
        {
            var hasEnabledWinner = winners.TryGetValue(path, out var enabledWinner);
            var winner = hasEnabledWinner
                ? enabledWinner!
                : recordWinners[path];
            previousWinners.TryGetValue(path, out var priorWinner);
            var targetRelative = Target(profileName, path);
            string? targetHash = null;
            var targetHashRead = false;
            string? TargetHash()
            {
                if (!targetHashRead)
                {
                    targetHash = HashFile(path);
                    targetHashRead = true;
                }
                return targetHash;
            }

            byte[]? source = null;
            string? sourceHash = null;
            var preserveTarget = preserveTargets?.Contains((winner.Key, path)) ?? false;
            if (!preserveTarget
                && pendingFiles is not null
                && pendingFiles.TryGetValue((winner.Key, path), out var pendingTarget))
            {
                source = pendingTarget;
                sourceHash = AtomicFile.Sha256(pendingTarget);
            }
            else if (!preserveTarget)
            {
                var winnerFile = winner.Files.First(file =>
                    string.Equals(file.Path, path, StringComparison.Ordinal));
                if (winnerFile.ShadowPath.Length > 0)
                {
                    var shadowBytes = ReadFile(winnerFile.ShadowPath);
                    if (shadowBytes is not null)
                    {
                        source = shadowBytes;
                        sourceHash = AtomicFile.Sha256(shadowBytes);
                    }
                }
            }
            if (source is not null)
            {
                var currentTargetHash = TargetHash();
                if (!string.Equals(currentTargetHash, sourceHash, StringComparison.Ordinal)
                    && (currentTargetHash is null
                        || IsStoreOwned(previousTargets, path, currentTargetHash)))
                {
                    AddWrite(targetRelative, source);
                }
            }
            var keepWinnerShadow = false;
            if (source is not null)
            {
                var currentTarget = TargetHash();
                if (currentTarget is not null
                    && !(pendingFiles?.ContainsKey((winner.Key, path)) ?? false)
                    && !string.Equals(currentTarget, sourceHash, StringComparison.Ordinal)
                    && !IsStoreOwned(previousTargets, path, currentTarget))
                {
                    // The target carries bytes this store did not place, so the winner cannot be
                    // materialized without destroying them. Keep the winner's shadow.
                    keepWinnerShadow = true;
                }
            }

            foreach (var owner in group)
            {
                var file = owner.Files.First(candidate =>
                    string.Equals(candidate.Path, path, StringComparison.Ordinal));
                var isWinner = string.Equals(
                    owner.Key, winner.Key, StringComparison.OrdinalIgnoreCase);
                var newSha = file.Sha256;
                var newShadow = isWinner && !keepWinnerShadow
                    ? string.Empty
                    : isWinner
                        ? file.ShadowPath
                        : ProfileFileOwners.ShadowPath(owner, path);
                if (!isWinner)
                {
                    var shadowRelative = Target(profileName, newShadow);
                    if (pendingFiles is not null
                        && pendingFiles.TryGetValue((owner.Key, path), out var pendingShadow))
                    {
                        AddWrite(shadowRelative, pendingShadow);
                    }
                    else if (!(pendingPaths?.Contains(shadowRelative) ?? false)
                        && !string.Equals(HashFile(newShadow), newSha, StringComparison.Ordinal)
                        && priorWinner is not null
                        && string.Equals(
                            priorWinner.Key, owner.Key, StringComparison.OrdinalIgnoreCase))
                    {
                        var captured = ReadFile(path);
                        if (captured is not null)
                        {
                            newSha = AtomicFile.Sha256(captured);
                            AddWrite(shadowRelative, captured);
                        }
                    }
                }
                if (newShadow.Length == 0 && file.ShadowPath.Length > 0
                    && string.Equals(
                        HashFile(file.ShadowPath), file.Sha256, StringComparison.Ordinal))
                {
                    AddDelete(Target(profileName, file.ShadowPath), file.Sha256);
                }
                updated[UpdateKey(owner, path)] = new ManagedFile(path, newSha)
                {
                    ShadowPath = newShadow,
                };
            }

        }

        if (previous is not null)
        {
            foreach (var package in previous.Packages)
            {
                foreach (var file in package.Files)
                {
                    if (updated.ContainsKey(UpdateKey(package, file.Path)))
                        continue;
                    if (file.ShadowPath.Length > 0
                        && string.Equals(
                            HashFile(file.ShadowPath), file.Sha256, StringComparison.Ordinal))
                    {
                        AddDelete(Target(profileName, file.ShadowPath), file.Sha256);
                    }
                    if (!owners.ContainsKey(file.Path)
                        && string.Equals(
                            HashFile(file.Path), file.Sha256, StringComparison.Ordinal))
                    {
                        AddDelete(Target(profileName, file.Path), file.Sha256);
                    }
                }
            }
        }

        var packages = document.Packages
            .Select(package => package with
            {
                Files = package.Files
                    .Select(file => updated[UpdateKey(package, file.Path)])
                    .ToArray(),
            })
            .ToArray();
        return new ProfileFileMaterialization(
            document with { Packages = packages },
            writes.Select(pair => new ProfileFileWrite(pair.Key, pair.Value)).ToArray(),
            deletes.Values.ToArray());
    }

    private static bool IsStoreOwned(
        IReadOnlyDictionary<string, HashSet<string>> previousTargets,
        string path,
        string hash) =>
        !previousTargets.TryGetValue(path, out var hashes) || hashes.Contains(hash);
}

using System.Text.Json;
using Re.GameFamilies.Loaders;
using Re.GameFamilies.Thunderstore;
using Re.GameKit;
using Re.Vocab.Core;

namespace Re.Module.Recipes;

/// <summary>One exact package a share or apply request names.</summary>
internal sealed record RecipePackagePin(
    string Namespace,
    string Name,
    string Version,
    bool Enabled);

/// <summary>The stable outcome of a mod lifecycle operation. <see cref="Code"/> is null for a
/// successful change and one of the <see cref="RecipePackageCodes"/> constants otherwise.</summary>
internal sealed record RecipePackageChange(
    bool Succeeded,
    string? Code,
    string Detail,
    IReadOnlyList<string> Packages,
    IReadOnlyList<string> Warnings) : ICommandOutcome, IPresentableResult
{
    public static RecipePackageChange Failed(
        string code,
        string detail,
        IReadOnlyList<string>? warnings = null) =>
        new(false, code, detail, [], warnings ?? []);

    public IReadOnlyList<ResultField> Describe() =>
    [
        new("Succeeded", Succeeded ? "yes" : "no"),
        new("Code", Code),
        new("Detail", Detail),
        .. Packages.Select(package => new ResultField("Package", package)),
        .. Warnings.Select(warning => new ResultField("Warning", warning)),
    ];
}

/// <summary>One Thunderstore search hit.</summary>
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
    public const string LoaderRequirement = "RECIPE_LOADER_REQUIREMENT";
    public const string LoaderNotInstalled = "RECIPE_LOADER_NOT_INSTALLED";
    public const string LoaderIntegrity = "RECIPE_LOADER_INTEGRITY";
    public const string WriteRefused = "RECIPE_WRITE_REFUSED";
    public const string Thunderstore = "RECIPE_THUNDERSTORE";
    public const string ThunderstoreNotFound = "RECIPE_THUNDERSTORE_NOT_FOUND";
    public const string ThunderstoreRateLimited = "RECIPE_THUNDERSTORE_RATE_LIMITED";
    public const string ThunderstoreNetwork = "RECIPE_THUNDERSTORE_NETWORK";
}

/// <summary>The mod lifecycle over one pack's active (or named) profile: search, outdated, update,
/// enable/disable, exact apply and repair. Every mutation is planned first and written through the
/// profile journal; only files whose recorded hash still matches are removed. It never writes
/// outside the profile roots and never invents a package identity.</summary>
internal sealed class RecipePackageService
{
    private readonly RecipeRuntime _runtime;
    private readonly Func<GamePack, IThunderstoreClient> _clients;

    public RecipePackageService(
        RecipeRuntime runtime,
        Func<GamePack, IThunderstoreClient>? clients = null)
    {
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _clients = clients ?? (pack => _runtime.CreateClient(pack));
    }

    public async Task<IReadOnlyList<RecipeSearchRow>> SearchAsync(
        GamePack pack,
        string query,
        int limit,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(pack);
        var client = _clients(pack);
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

    public async Task<IReadOnlyList<RecipeOutdatedRow>> OutdatedAsync(
        GamePack pack,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(pack);
        var context = _runtime.InspectContext(pack, ct);
        var profileName = context.Profiles.ActiveName;
        if (profileName is null)
            return [];
        var document = context.Profiles.Read(profileName);
        var client = _clients(pack);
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

    public Task<RecipePackageChange> UpdateAsync(
        GamePack pack,
        IReadOnlyList<string> tokens,
        bool all,
        CancellationToken ct) =>
        GuardAsync(() => UpdateCoreAsync(pack, tokens, all, ct));

    public Task<RecipePackageChange> SetEnabledAsync(
        GamePack pack,
        IReadOnlyList<string> tokens,
        bool enabled,
        bool force,
        CancellationToken ct) =>
        GuardAsync(() => SetEnabledCoreAsync(pack, tokens, enabled, force, ct));

    public Task<RecipePackageChange> ApplyExactAsync(
        GamePack pack,
        string profileName,
        IReadOnlyList<RecipePackagePin> packages,
        bool replace,
        CancellationToken ct) =>
        GuardAsync(() => ApplyExactCoreAsync(pack, profileName, packages, replace, ct));

    private async Task<RecipePackageChange> UpdateCoreAsync(
        GamePack pack,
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
        var profileName = profiles.ActiveName;
        if (profileName is null)
            return RecipePackageChange.Failed(
                RecipePackageCodes.ProfileMissing,
                $"No profile is active for '{pack.Id}'. Create or select one first.");
        var document = profiles.Read(profileName);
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
                    $"Not installed in '{profileName}': {string.Join(", ", unmatched)}.");
            }
        }
        if (selected.Count == 0)
        {
            return new RecipePackageChange(
                true, null, "No installed packages were named.", [], []);
        }

        var client = _clients(pack);
        using var lease = client as IDisposable;
        var family = LoaderFamilies.Require(pack.Loader.Primitive);
        var warnings = new List<string>();
        var packages = document.Packages.ToDictionary(
            package => package.Key, StringComparer.OrdinalIgnoreCase);
        var selectedKeys = selected
            .Select(package => package.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var owners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var package in document.Packages.Where(
            package => !selectedKeys.Contains(package.Key)))
        {
            foreach (var file in package.Files)
                owners[file.Path] = package.Key;
        }

        var writes = new List<ProfileFileWrite>();
        var deletes = new Dictionary<string, ManagedFile>(StringComparer.Ordinal);
        var changed = new List<string>();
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
            var download = await client.DownloadAsync(latest, ct).ConfigureAwait(false);
            var files = family.Map(
                download.Bytes,
                latest.Namespace,
                latest.Name,
                pack.Profile.Variant,
                warnings);
            if (files.Count == 0)
            {
                warnings.Add($"{latest.Key} {latest.Version} contained no installable files.");
                continue;
            }
            var paths = files
                .Select(file => file.Path)
                .ToHashSet(StringComparer.Ordinal);
            foreach (var file in files)
            {
                if (owners.TryGetValue(file.Path, out var owner)
                    && !string.Equals(owner, current.Key, StringComparison.OrdinalIgnoreCase))
                {
                    return RecipePackageChange.Failed(
                        RecipePackageCodes.PackageCollision,
                        $"{current.Key} and {owner} both write '{file.Path}' into "
                        + $"'{profileName}'.");
                }
                owners[file.Path] = current.Key;
            }
            foreach (var previous in current.Files)
            {
                if (paths.Contains(previous.Path)
                    || !FileMatches(context.Layout, profileName, previous))
                {
                    continue;
                }
                deletes[$"profiles/{profileName}/{previous.Path}"] = new ManagedFile(
                    $"profiles/{profileName}/{previous.Path}", previous.Sha256);
            }
            var owned = new List<ManagedFile>();
            foreach (var file in files)
            {
                var target = Path.Combine(
                    context.Layout.ProfileRoot(profileName), file.Path);
                if (!(IsConfig(family.ConfigRoots, file.Path) && File.Exists(target)))
                {
                    writes.Add(new ProfileFileWrite(
                        $"profiles/{profileName}/{file.Path}", file.Content));
                }
                owned.Add(new ManagedFile(file.Path, AtomicFile.Sha256(file.Content)));
            }
            packages[current.Key] = new InstalledPackage(
                latest.Namespace,
                latest.Name,
                latest.Version,
                latest.Dependencies,
                current.Enabled,
                owned);
            changed.Add(current.Key);
        }

        if (changed.Count == 0)
        {
            return new RecipePackageChange(
                true, null, "Everything is up to date.", [], warnings);
        }
        var available = packages.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var key in changed)
        {
            var updatedPackage = packages[key];
            foreach (var dependencyText in updatedPackage.Dependencies)
            {
                if (!ThunderstorePackageSpec.TryParse(dependencyText, out var dependency))
                {
                    warnings.Add(
                        $"{updatedPackage.Key} names a dependency this launcher cannot parse: "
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
                            $"{updatedPackage.Key} requires loader {dependency.Key}"
                            + $"@{requiredVersion}, but pack '{pack.Id}' pins "
                            + $"{pack.Loader.Package.Owner}/{pack.Loader.Package.Name}"
                            + $"@{pack.Loader.Package.Version}.");
                    }
                    continue;
                }
                if (!available.Contains(dependency.Key))
                {
                    return RecipePackageChange.Failed(
                        RecipePackageCodes.PackageMissing,
                        $"{updatedPackage.Key} {updatedPackage.Version} now requires "
                        + $"{dependency.Key}"
                        + (dependency.Version is null ? string.Empty : "@" + dependency.Version)
                        + ", which is not installed. Install that package, then update again.");
                }
            }
        }
        var updated = document with
        {
            Packages = packages.Values
                .OrderBy(package => package.Key, StringComparer.OrdinalIgnoreCase)
                .ToArray(),
        };
        writes.Add(new ProfileFileWrite(
            $"profiles/{profileName}/profile.json",
            JsonSerializer.SerializeToUtf8Bytes(updated, AtomicFile.JsonOptions)));
        await profiles.ApplyAsync(
            new ProfileChange(profileName, writes, deletes.Values.ToArray()), ct)
            .ConfigureAwait(false);
        return new RecipePackageChange(
            true,
            null,
            $"Updated {changed.Count} package(s) in '{profileName}'.",
            changed,
            warnings);
    }

    private Task<RecipePackageChange> SetEnabledCoreAsync(
        GamePack pack,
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
            var result = context.Profiles.SetEnabled(tokens, enabled, force);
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
        CancellationToken ct)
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

        var client = _clients(pack);
        using var lease = client as IDisposable;
        var family = LoaderFamilies.Require(pack.Loader.Primitive);
        var warnings = new List<string>();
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
                    $"Thunderstore returned {version.FullVersion} for "
                    + $"{pin.Namespace}/{pin.Name}@{pin.Version}.");
            }
            var download = await client.DownloadAsync(version, ct).ConfigureAwait(false);
            var files = family.Map(
                download.Bytes,
                version.Namespace,
                version.Name,
                pack.Profile.Variant,
                warnings);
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
                version.Dependencies,
                pin.Enabled,
                owned), files));
        }
        var pinnedKeys = prepared
            .Select(item => item.Package.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        InstalledPackage[] retained = replace
            ? []
            : document.Packages
                .Where(package => !pinnedKeys.Contains(package.Key))
                .ToArray();
        var available = prepared
            .Select(item => item.Package.Key)
            .Concat(retained.Select(package => package.Key))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (package, _) in prepared)
        {
            foreach (var dependencyText in package.Dependencies)
            {
                if (!ThunderstorePackageSpec.TryParse(dependencyText, out var dependency))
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
                if (!available.Contains(dependency.Key))
                {
                    return RecipePackageChange.Failed(
                        RecipePackageCodes.PackageMissing,
                        $"{package.Key} requires {dependency.Key}"
                        + (dependency.Version is null ? string.Empty : "@" + dependency.Version)
                        + $", which is not in '{profileName}'. Add that exact package to the "
                        + "profile first.");
                }
            }
        }
        var owners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var package in retained)
        {
            foreach (var file in package.Files)
                owners[file.Path] = package.Key;
        }
        var writePaths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (package, files) in prepared)
        {
            foreach (var file in files)
            {
                if (owners.TryGetValue(file.Path, out var owner))
                {
                    return RecipePackageChange.Failed(
                        RecipePackageCodes.PackageCollision,
                        $"{package.Key} and {owner} both write '{file.Path}' into "
                        + $"'{profileName}'.");
                }
                if (!writePaths.Add(file.Path))
                {
                    return RecipePackageChange.Failed(
                        RecipePackageCodes.PackageCollision,
                        $"More than one package writes '{file.Path}' into '{profileName}'.");
                }
                owners[file.Path] = package.Key;
            }
        }

        var deletes = new Dictionary<string, ManagedFile>(StringComparer.Ordinal);
        foreach (var previous in document.Packages)
        {
            if (!replace && !pinnedKeys.Contains(previous.Key))
                continue;
            foreach (var file in previous.Files)
            {
                if (writePaths.Contains(file.Path)
                    || !FileMatches(context.Layout, profileName, file))
                {
                    continue;
                }
                var target = $"profiles/{profileName}/{file.Path}";
                deletes[target] = new ManagedFile(target, file.Sha256);
            }
        }

        var writes = new List<ProfileFileWrite>();
        foreach (var (_, files) in prepared)
        {
            foreach (var file in files)
            {
                var target = Path.Combine(
                    context.Layout.ProfileRoot(profileName), file.Path);
                if (!(IsConfig(family.ConfigRoots, file.Path) && File.Exists(target)))
                {
                    writes.Add(new ProfileFileWrite(
                        $"profiles/{profileName}/{file.Path}", file.Content));
                }
            }
        }
        var updated = document with
        {
            Packages = retained
                .Concat(prepared.Select(item => item.Package))
                .OrderBy(package => package.Key, StringComparer.OrdinalIgnoreCase)
                .ToArray(),
        };
        writes.Add(new ProfileFileWrite(
            $"profiles/{profileName}/profile.json",
            JsonSerializer.SerializeToUtf8Bytes(updated, AtomicFile.JsonOptions)));
        await profiles.ApplyAsync(
            new ProfileChange(profileName, writes, deletes.Values.ToArray()), ct)
            .ConfigureAwait(false);
        return new RecipePackageChange(
            true,
            null,
            $"Applied {prepared.Count} package(s) to '{profileName}'.",
            prepared.Select(item => item.Package.Key).ToArray(),
            warnings);
    }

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
        exception is ThunderstoreException
            or IOException
            or InvalidDataException
            or InvalidOperationException
            or UnauthorizedAccessException
            or PathSafetyException;

    internal static string CodeFor(Exception exception) => exception switch
    {
        ThunderstoreVerificationException verification => verification.Code,
        ThunderstoreNotFoundException => RecipePackageCodes.ThunderstoreNotFound,
        ThunderstoreRateLimitedException => RecipePackageCodes.ThunderstoreRateLimited,
        ThunderstoreNetworkException => RecipePackageCodes.ThunderstoreNetwork,
        ThunderstoreException => RecipePackageCodes.Thunderstore,
        InvalidDataException => RecipePackageCodes.PackageArchive,
        UnauthorizedAccessException or PathSafetyException => RecipePackageCodes.WriteRefused,
        IOException => RecipePackageCodes.WriteRefused,
        InvalidOperationException => RecipePackageCodes.Refused,
        _ => RecipePackageCodes.Refused,
    };

    private static bool IsConfig(IReadOnlyList<string> roots, string path) =>
        roots.Any(root => path.StartsWith(root + "/", StringComparison.Ordinal));

    private static bool IsLoader(GamePack pack, string @namespace, string name) =>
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

    private static bool FileMatches(
        LoaderLayout layout,
        string profileName,
        ManagedFile file)
    {
        var path = Path.Combine(layout.ProfileRoot(profileName), file.Path);
        return File.Exists(path)
            && string.Equals(
                AtomicFile.Sha256File(path), file.Sha256, StringComparison.Ordinal);
    }

    /// <summary>Compares the semantic versions Thunderstore uses: three numeric components and an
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

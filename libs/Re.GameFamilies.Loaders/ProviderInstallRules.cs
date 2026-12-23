using Re.GameKit;
using Re.Product;

namespace Re.GameFamilies.Loaders;

/// <summary>One explicit manual install mapping: archive entries under <paramref name="ArchivePrefix"/>
/// land under <paramref name="TargetPrefix"/> in the profile. An empty archive prefix maps the
/// archive root; an empty target prefix maps to the profile root. A mapping is provider code, not
/// pack data, and it matches a literal path prefix only — never a glob or regex.</summary>
public sealed record ManualInstallMapping(string ArchivePrefix, string TargetPrefix);

/// <summary>Ready-made compiled install rules for the common provider dialects. A provider adds a
/// FOMOD or manual install path by contributing one rule to
/// <see cref="LoaderFamily.InstallRules"/>; Recipes does not change and a pack never carries the
/// rule. Both factories read bytes already downloaded by the caller and never write a game
/// target.</summary>
public static class ProviderInstallRules
{
    /// <summary>A rule that claims archives carrying <c>fomod/ModuleConfig.xml</c>. With no
    /// answers it returns the FOMOD groups still needing an answer; with answers it resolves the
    /// selected sources from the same archive bytes and preserves the FOMOD plan hash. File
    /// dependencies use the request's optional installed-file inventory when present; an absent
    /// inventory stays an explicit unresolved warning rather than a guess. A selected source that
    /// the archive does not carry is refused with
    /// <see cref="LoaderInstallPlanException.InvalidPlan"/>.</summary>
    /// <param name="id">Stable rule id recorded on the installed package.</param>
    /// <param name="modType">Stable provider mod type recorded on the installed package.</param>
    /// <param name="priority">Rule priority; higher runs first.</param>
    /// <param name="gameVersion">The game version used to evaluate FOMOD game dependencies, or
    /// null when the family does not know one.</param>
    /// <param name="mapDestination">Optional provider mapping of a FOMOD destination to a
    /// provider-relative profile path. When null, the destination is used unchanged.</param>
    public static LoaderInstallRule FomodInstallRule(
        string id,
        string modType,
        int priority = 0,
        string? gameVersion = null,
        Func<string, string>? mapDestination = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(modType);
        return new LoaderInstallRule(
            id,
            modType,
            priority,
            (zip, request, _) => PlanFomod(
                id, modType, gameVersion, mapDestination, zip, request));
    }

    /// <summary>A rule that maps explicit archive prefixes into profile-relative target prefixes.
    /// Directories are skipped, archive-root documentation is skipped, and every target is
    /// checked as a confined relative path. Mappings are tried in order; the first archive prefix
    /// that contains an entry owns it. An archive with no mapped file is not this rule's dialect,
    /// so the rule returns null.</summary>
    /// <param name="id">Stable rule id recorded on the installed package.</param>
    /// <param name="modType">Stable provider mod type recorded on the installed package.</param>
    /// <param name="mappings">The literal archive-prefix to target-prefix mappings.</param>
    /// <param name="priority">Rule priority; higher runs first.</param>
    public static LoaderInstallRule ManualInstallRule(
        string id,
        string modType,
        IReadOnlyList<ManualInstallMapping> mappings,
        int priority = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(modType);
        ArgumentNullException.ThrowIfNull(mappings);
        var compiled = mappings
            .Select(mapping => new ManualInstallMapping(
                NormalizePrefix(mapping.ArchivePrefix),
                NormalizePrefix(mapping.TargetPrefix)))
            .ToArray();
        return new LoaderInstallRule(
            id,
            modType,
            priority,
            (zip, _, _) => PlanManual(id, modType, compiled, zip));
    }

    private static LoaderInstallPlan? PlanFomod(
        string id,
        string modType,
        string? gameVersion,
        Func<string, string>? mapDestination,
        byte[] zip,
        LoaderInstallRequest request)
    {
        var entries = ArchiveReader.Read(zip);
        var configPath = FindConfig(entries);
        if (configPath is null)
            return null;

        ContentFomodPlan plan;
        try
        {
            plan = ContentFomodPlanner.Plan(
                zip,
                gameVersion,
                new ContentInstallChoices(request.Choices),
                request.Inventory);
        }
        catch (ContentCapabilityException exception)
        {
            throw new LoaderInstallPlanException(
                LoaderInstallPlanException.InvalidPlan, exception.Message);
        }

        if (!plan.CanApply)
        {
            var requiredGroups = plan.Conflicts
                .Where(conflict => string.Equals(
                    conflict.Kind,
                    ContentFomodErrorCodes.ChoiceRequired,
                    StringComparison.Ordinal))
                .Select(conflict => conflict.Target.RelativePath)
                .ToHashSet(StringComparer.Ordinal);
            var other = plan.Conflicts
                .FirstOrDefault(conflict => !string.Equals(
                    conflict.Kind,
                    ContentFomodErrorCodes.ChoiceRequired,
                    StringComparison.Ordinal));
            if (other is not null || requiredGroups.Count == 0)
            {
                throw new LoaderInstallPlanException(
                    LoaderInstallPlanException.InvalidPlan,
                    other?.Message
                        ?? $"The FOMOD plan for '{request.Name}' cannot be applied.");
            }

            var groups = plan.ChoiceGroups
                .Where(group => requiredGroups.Contains(group.Id))
                .Select(group => new InstallChoiceGroup(
                    group.Id,
                    group.Label,
                    group.Options
                        .Select(option => new InstallChoiceOption(option.Id, option.Label))
                        .ToArray(),
                    group.Multiple))
                .ToArray();
            if (groups.Length == 0)
            {
                throw new LoaderInstallPlanException(
                    LoaderInstallPlanException.InvalidPlan,
                    $"The FOMOD plan for '{request.Name}' needs a choice but reports no group.");
            }
            return new LoaderInstallPlan(id, modType, [], groups, plan.Warnings)
            {
                PlanHash = plan.PlanHash,
                Installer = "fomod",
            };
        }

        var available = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (entry.IsDirectory)
                continue;
            if (!available.TryAdd(entry.Path, entry.Content))
            {
                throw new LoaderInstallPlanException(
                    LoaderInstallPlanException.InvalidPlan,
                    $"The archive contains '{entry.Path}' more than once.");
            }
        }
        var dataRoot = configPath[..^"fomod/ModuleConfig.xml".Length];
        var files = new List<PackageFile>(plan.Files.Count);
        foreach (var file in plan.Files)
        {
            var source = dataRoot + file.Source.Replace('\\', '/');
            if (!available.TryGetValue(source, out var content))
            {
                throw new LoaderInstallPlanException(
                    LoaderInstallPlanException.InvalidPlan,
                    $"The FOMOD plan selects '{file.Source}', which the archive does not carry.");
            }
            var destination = mapDestination is null
                ? file.Destination
                : mapDestination(file.Destination);
            if (!IsSafeRelative(destination))
            {
                throw new LoaderInstallPlanException(
                    LoaderInstallPlanException.InvalidPlan,
                    $"The FOMOD destination '{destination}' is not a confined relative path.");
            }
            files.Add(new PackageFile(destination, content));
        }

        return new LoaderInstallPlan(id, modType, files, [], plan.Warnings)
        {
            PlanHash = plan.PlanHash,
            Installer = "fomod",
        };
    }

    private static LoaderInstallPlan? PlanManual(
        string id,
        string modType,
        IReadOnlyList<ManualInstallMapping> mappings,
        byte[] zip)
    {
        var files = new List<PackageFile>();
        foreach (var entry in ArchiveReader.Read(zip))
        {
            if (entry.IsDirectory || ArchiveReader.IsRootDocumentation(entry.Path))
                continue;
            if (Match(mappings, entry.Path) is not { } matched)
                continue;
            var (mapping, remainder) = matched;
            var target = mapping.TargetPrefix.Length == 0
                ? remainder
                : $"{mapping.TargetPrefix}/{remainder}";
            if (!IsSafeRelative(target))
            {
                throw new LoaderInstallPlanException(
                    LoaderInstallPlanException.InvalidPlan,
                    $"The manual mapping for '{entry.Path}' produces the unsafe path '{target}'.");
            }
            files.Add(new PackageFile(target, entry.Content));
        }
        return files.Count == 0
            ? null
            : new LoaderInstallPlan(id, modType, files, [], [])
            {
                Installer = "manual",
            };
    }

    private static string? FindConfig(IReadOnlyList<ArchiveEntryData> entries) =>
        entries
            .Where(entry => !entry.IsDirectory && IsConfigPath(entry.Path))
            .Select(entry => entry.Path)
            .OrderBy(path => path.Count(character => character == '/'))
            .ThenBy(path => path, StringComparer.Ordinal)
            .FirstOrDefault();

    private static bool IsConfigPath(string path) =>
        path.Equals("fomod/ModuleConfig.xml", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith("/fomod/ModuleConfig.xml", StringComparison.OrdinalIgnoreCase);

    private static (ManualInstallMapping Mapping, string Remainder)? Match(
        IReadOnlyList<ManualInstallMapping> mappings,
        string path)
    {
        foreach (var mapping in mappings)
        {
            var prefix = mapping.ArchivePrefix;
            if (prefix.Length == 0)
                return (mapping, path);
            if (path.StartsWith(prefix + "/", StringComparison.Ordinal))
                return (mapping, path[(prefix.Length + 1)..]);
        }
        return null;
    }

    private static string NormalizePrefix(string prefix) =>
        prefix.Trim().TrimEnd('/');

    private static bool IsSafeRelative(string path) =>
        !string.IsNullOrEmpty(path)
        && !path.Contains('\\', StringComparison.Ordinal)
        && PathSafety.TryRelative(path, out var normalized)
        && string.Equals(normalized, path, StringComparison.Ordinal);
}

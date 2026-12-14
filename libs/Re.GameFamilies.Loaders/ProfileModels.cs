namespace Re.GameFamilies.Loaders;

/// <summary>One file a package owns inside its profile, relative to the profile root.</summary>
/// <param name="Path">Forward-slash path relative to the profile root.</param>
/// <param name="Sha256">Lowercase SHA-256 of the bytes this store placed.</param>
public sealed record ManagedFile(string Path, string Sha256);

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
    string Path);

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

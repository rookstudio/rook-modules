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
}

/// <summary>The durable profile document. Only the active profile is linked into the game.</summary>
/// <param name="Packages">Every package recorded in the profile.</param>
public sealed record ProfileDocument(IReadOnlyList<InstalledPackage> Packages)
{
    /// <summary>The schema this build writes.</summary>
    public int SchemaVersion { get; init; } = 1;

    /// <summary>The profile's directory name.</summary>
    public string Name { get; init; } = ProfileNames.DefaultName;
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

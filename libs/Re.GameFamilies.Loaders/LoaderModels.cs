namespace Re.GameFamilies.Loaders;

/// <summary>One file the loader install wrote, relative to the game directory, with the hash that
/// proves it is still the file this launcher created.</summary>
/// <param name="Path">Forward-slash path relative to the game directory.</param>
/// <param name="Sha256">Lowercase SHA-256 of the bytes written.</param>
public sealed record LoaderFile(string Path, string Sha256);

/// <summary>The durable record of one loader installation.</summary>
/// <param name="Files">Every file the installation owns.</param>
public sealed record LoaderManifest(IReadOnlyList<LoaderFile> Files)
{
    /// <summary>The manifest schema this build writes.</summary>
    public int SchemaVersion { get; init; } = 1;

    /// <summary>The loader package version installed, when known.</summary>
    public string? Version { get; init; }
}

/// <summary>What an inspection found wrong with an installed loader tree.</summary>
[Flags]
public enum LoaderIntegrity
{
    /// <summary>Integrity was not evaluated, because the loader has no game directory or no
    /// usable manifest.</summary>
    None = 0,

    /// <summary>Every recorded file exists with its recorded bytes and no unrecorded files exist
    /// under the loader-owned directories.</summary>
    Verified = 1,

    /// <summary>One or more recorded files are absent.</summary>
    Missing = 2,

    /// <summary>One or more recorded files changed after installation, a recorded path is
    /// outside the allowlist, or the manifest itself is unusable.</summary>
    Tampered = 4,

    /// <summary>Files exist under the loader-owned directories that the manifest does not
    /// record.</summary>
    Extra = 8,
}

/// <summary>The local loader state. <see cref="Installed"/> requires the preloader, every declared
/// top-level file, the manifest and no missing or tampered recorded file. Extra files are reported
/// through <see cref="Integrity"/> without making an otherwise intact loader unusable.</summary>
/// <param name="Installed">Whether the loader can run.</param>
/// <param name="Detail">A human-readable explanation of the current state.</param>
/// <param name="Version">The recorded loader version, when known.</param>
/// <param name="FileCount">How many files the manifest records.</param>
/// <param name="PreloaderPresent">Whether the preloader file exists.</param>
/// <param name="TopLevelPresent">Whether every declared top-level file exists.</param>
/// <param name="ManifestPresent">Whether a loader manifest exists.</param>
public sealed record LoaderState(
    bool Installed,
    string Detail,
    string? Version,
    int FileCount,
    bool PreloaderPresent,
    bool TopLevelPresent,
    bool ManifestPresent)
{
    /// <summary>What the byte-level inspection found. Profiles bound to active links are excluded
    /// from the check; their content belongs to the profile store.</summary>
    public LoaderIntegrity Integrity { get; init; } = LoaderIntegrity.None;

    /// <summary>Recorded files that are absent.</summary>
    public IReadOnlyList<string> MissingFiles { get; init; } = [];

    /// <summary>Recorded files whose bytes no longer match the manifest.</summary>
    public IReadOnlyList<string> TamperedFiles { get; init; } = [];

    /// <summary>Files under the loader-owned directories that the manifest does not record.</summary>
    public IReadOnlyList<string> ExtraFiles { get; init; } = [];
}

/// <summary>The result of installing the loader.</summary>
/// <param name="State">The state observed after the operation.</param>
/// <param name="Written">How many allowlisted files were written.</param>
/// <param name="Removed">How many previously owned files were removed.</param>
/// <param name="Warnings">Files deliberately kept or left untouched.</param>
public sealed record LoaderInstallResult(
    LoaderState State,
    int Written,
    int Removed,
    IReadOnlyList<string> Warnings)
{
    /// <summary>Whether the loader was already installed and nothing needed writing.</summary>
    public bool AlreadyInstalled { get; init; }
}

/// <summary>The result of removing the loader, including changed files deliberately kept.</summary>
/// <param name="Deleted">How many files were deleted.</param>
/// <param name="Kept">Files that were left in place.</param>
/// <param name="Warnings">Why files were left in place.</param>
public sealed record LoaderRemoval(
    int Deleted,
    IReadOnlyList<string> Kept,
    IReadOnlyList<string> Warnings);

/// <summary>How far an interrupted loader installation got.</summary>
internal enum LoaderTransactionPhase
{
    /// <summary>Files are being staged. The installed loader is untouched and the staging
    /// directory is discarded on recovery.</summary>
    Staged = 0,

    /// <summary>The staged set is complete and verified. Recovery finishes the commit from the
    /// staging directory.</summary>
    Committing = 1,
}

/// <summary>The durable record of one loader installation in flight. It carries the complete new
/// manifest and the deletions the commit still has to apply, so a crash can always be reconciled
/// without guessing from a half-written game tree.</summary>
/// <param name="Phase">Whether staging is still in progress or the commit has begun.</param>
/// <param name="Manifest">The manifest the commit writes when it completes.</param>
internal sealed record LoaderTransaction(
    LoaderTransactionPhase Phase,
    LoaderManifest Manifest)
{
    /// <summary>The transaction schema this build writes.</summary>
    public int SchemaVersion { get; init; } = 1;

    /// <summary>Files the commit removes once every staged file is in place.</summary>
    public IReadOnlyList<LoaderFile> Deletions { get; init; } = [];

    /// <summary>The unique staging directory this transaction owns. Null only for a legacy
    /// transaction that used the shared staging path.</summary>
    public string? StagingId { get; init; }
}

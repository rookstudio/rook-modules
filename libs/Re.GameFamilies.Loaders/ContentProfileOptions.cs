namespace Re.GameFamilies.Loaders;

/// <summary>The family-specific shape of a content profile: the directory that holds content
/// inside the game and profile (empty for a game-root family such as MelonLoader), the content
/// directories, and the two hooks that differ between families.</summary>
public sealed record ContentProfileOptions
{
    /// <summary>The content directory under both the game and the profile, as a normalized
    /// relative path; empty means the game or profile root itself. A nested root such as
    /// <c>Northstar/R2Northstar</c> is allowed; every segment is still confined.</summary>
    public string ContentRoot { get; init; } = string.Empty;

    /// <summary>The directories linked into the game; tokens, not paths. The family must supply at
    /// least one directory.</summary>
    public IReadOnlyList<string> ContentDirectories { get; init; } = [];

    /// <summary>Writes a new profile seeds from the installed loader, when it has a seed.</summary>
    public Func<string, IReadOnlyList<ProfileFileWrite>>? SeedWrites { get; init; }

    /// <summary>Whether an existing game directory belongs to the loader and may be adopted
    /// without explicit consent.</summary>
    public Func<string, bool>? IsManagedContentDirectory { get; init; }

    /// <summary>Loader-owned files derived from the profile document, such as a load-order file.
    /// They are rewritten on create, activation and every profile save; a family that needs no
    /// derived file leaves this empty.</summary>
    public Func<ProfileDocument, IReadOnlyList<ProfileFileWrite>>? ActivationWrites { get; init; }

    /// <summary>Whether activation overlays individual profile files into the game content
    /// directories instead of linking a whole directory. A loader that ships built-in mods under
    /// the same directory needs this mode; a whole-directory link would hide them.</summary>
    public bool MergeContent { get; init; }

    /// <summary>Whether one game-relative path belongs to the installed loader. A merge refuses
    /// to overwrite such a file, so a user package can never replace a loader built-in.</summary>
    public Func<string, bool>? IsLoaderOwnedFile { get; init; }
}

namespace Re.GameFamilies.Loaders;

/// <summary>One file a profile operation places, as the exact bytes it was resolved to.</summary>
/// <param name="RelativePath">Forward-slash path relative to the launcher data root.</param>
/// <param name="Content">The file's complete bytes.</param>
public sealed record ProfileFileWrite(string RelativePath, byte[] Content);

/// <summary>The complete file effect of one profile operation: everything it places and everything
/// it removes. It is a statement about content, not about scheduling; the writer decides order,
/// interruption and refusal.</summary>
/// <param name="ProfileName">The profile the operation belongs to; targets outside it are refused.</param>
/// <param name="Writes">Files to place, overwriting whatever is already there.</param>
/// <param name="Deletes">Files this operation owns and removes, with the bytes it last placed.
/// The writer re-checks the hash so a file changed after planning is never deleted.</param>
public sealed record ProfileChange(
    string ProfileName,
    IReadOnlyList<ProfileFileWrite> Writes,
    IReadOnlyList<ManagedFile> Deletes)
{
    /// <summary>The launcher file naming the active profile; the only target allowed outside the
    /// profile directory itself.</summary>
    public const string ActiveProfileTarget = "active-profile";

    /// <summary>An operation that changes no file.</summary>
    /// <param name="profileName">The profile the operation belongs to.</param>
    /// <returns>An empty change.</returns>
    public static ProfileChange Empty(string profileName) =>
        new(profileName, [], []);
}

/// <summary>Applies one resolved profile change. The production launcher implements this over its
/// journal so every placed or removed file is checked and recorded; the profile store never writes
/// a package file itself.</summary>
public interface IProfileWriter
{
    /// <summary>Applies the change completely or throws naming the step that did not settle.</summary>
    /// <param name="change">The files to place and remove.</param>
    /// <param name="ct">Cancellation for the operation.</param>
    Task ApplyAsync(ProfileChange change, CancellationToken ct);
}

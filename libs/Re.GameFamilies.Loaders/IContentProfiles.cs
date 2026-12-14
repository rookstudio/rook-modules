namespace Re.GameFamilies.Loaders;

/// <summary>The profile operations shared by every loader family: activation, named profiles,
/// package ownership and the file change applied through a journaled writer.</summary>
public interface IContentProfiles
{
    /// <summary>The active profile name, or null when none is recorded.</summary>
    string? ActiveName { get; }

    /// <summary>Every valid profile on disk.</summary>
    IReadOnlyList<ProfileSummary> List();

    /// <summary>Reads one profile document.</summary>
    ProfileDocument Read(string name);

    /// <summary>Creates a profile, including the family's seed files.</summary>
    ProfileSummary Create(string name);

    /// <summary>Links the profile into the game and records it as active.</summary>
    ProfileResult Activate(string name, bool adopt);

    /// <summary>Deletes an inactive profile.</summary>
    void Delete(string name);

    /// <summary>Creates or selects the default profile and returns its name.</summary>
    string EnsureDefaultActive();

    /// <summary>Ensures the active profile is linked into the game.</summary>
    ProfileResult EnsureActiveLinks();

    /// <summary>Applies a resolved file change.</summary>
    Task ApplyAsync(ProfileChange change, CancellationToken ct);

    /// <summary>Removes packages and their unchanged owned files.</summary>
    RemoveResult Remove(IReadOnlyList<string> tokens, bool force);

    /// <summary>Enables or disables packages in the active profile, refusing to orphan enabled
    /// dependents without <paramref name="force"/>.</summary>
    ToggleResult SetEnabled(IReadOnlyList<string> tokens, bool enabled, bool force);

    /// <summary>Enables or disables packages in one named profile, refusing to orphan enabled
    /// dependents without <paramref name="force"/>.</summary>
    ToggleResult SetEnabled(
        string profileName,
        IReadOnlyList<string> tokens,
        bool enabled,
        bool force);

    /// <summary>Replaces the active profile's explicit load order; every enabled package must be
    /// named exactly once.</summary>
    IReadOnlyList<string> SetLoadOrder(IReadOnlyList<string> entryIds);

    /// <summary>Replaces one named profile's explicit load order; every enabled package must be
    /// named exactly once.</summary>
    IReadOnlyList<string> SetLoadOrder(string profileName, IReadOnlyList<string> entryIds);
}

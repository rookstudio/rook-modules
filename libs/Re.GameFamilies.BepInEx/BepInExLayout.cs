namespace Re.GameFamilies.BepInEx;

/// <summary>The launcher-owned BepInEx state and, when installed, the game directory. The launcher
/// root holds profiles and the loader manifest; the game directory holds the loader and the content
/// links. No game-specific location is implied.</summary>
/// <param name="LauncherRoot">The launcher data directory that owns profiles and the manifest.</param>
/// <param name="GameDirectory">The game install directory, or null when the game is not installed.</param>
public sealed record BepInExLayout(string LauncherRoot, string? GameDirectory)
{
    /// <summary>Where the installed loader manifest is recorded.</summary>
    public string LoaderFile => Path.Combine(LauncherRoot, "loader.json");

    /// <summary>The directory that owns every profile.</summary>
    public string ProfilesRoot => Path.Combine(LauncherRoot, "profiles");

    /// <summary>The file naming the active profile.</summary>
    public string ActiveProfileFile => Path.Combine(LauncherRoot, "active-profile");

    /// <summary>The BepInEx directory inside the game install, or null when the game is absent.</summary>
    public string? BepInExDirectory =>
        GameDirectory is null ? null : Path.Combine(GameDirectory, "BepInEx");

    /// <summary>The directory one profile owns.</summary>
    public string ProfileRoot(string name) => Path.Combine(ProfilesRoot, name);

    /// <summary>The profile document inside one profile's directory.</summary>
    public string ProfileFile(string name) => Path.Combine(ProfileRoot(name), "profile.json");
}

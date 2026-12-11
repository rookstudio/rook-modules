using Re.Product;

namespace Re.Module.Library.Runtime;

/// <summary>Builds the status payload shared by the local recipe module and the optional
/// compatibility/prefix commands. It performs no I/O and starts no process.</summary>
public static class LibraryStatusViews
{
    public static LocalGameStatus StatusOf(
        LocalGame game,
        LocalLaunchProfile? selected = null,
        GameStats? stats = null,
        LibraryOverlayEntry? user = null)
    {
        ArgumentNullException.ThrowIfNull(game);
        var profiles = game.ProfileList.Select(ProfileStatus).ToArray();
        var profile = selected ?? game.DefaultProfile;
        var profileStatus = profile is null
            ? null
            : profiles.FirstOrDefault(item => item.Id.Equals(profile.Id, StringComparison.Ordinal));
        var readiness = profile is null
            ? new LocalReadiness(false, false, true, true, false, "No launch profile is configured.")
            : LibraryRunner.Inspect(profile);
        var command = profile is null ? "" : LibraryRunner.Build(profile, []).Display;
        var next = profileStatus is { Ready: true } ? PlayCommand(game, profile) : null;
        var metadata = game.MetadataOrEmpty;
        var artwork = game.ArtworkOrEmpty;
        var logo = user?.Artwork?.Logo ?? artwork.Logo;
        var cover = user?.Artwork?.Cover ?? artwork.Cover;
        var environmentKeys = profile is null ? [] : EnvironmentKeys(profile);
        return new LocalGameStatus(
            game.Id,
            game.Name,
            user?.SortName ?? game.SortName,
            metadata.Year,
            metadata.Developer,
            metadata.Publisher,
            metadata.Platform,
            metadata.Description,
            metadata.GenreList,
            user?.Categories ?? game.Categories ?? [],
            user?.Tags ?? game.Tags ?? [],
            user?.Favorite ?? game.Favorite,
            user?.Hidden ?? game.Hidden,
            user?.Notes ?? game.Notes,
            logo,
            Found(logo),
            cover,
            Found(cover),
            profile is null ? LibraryRunner.Native : DisplayRunner(profile.Runner),
            profile is null ? LibraryRunnerKinds.Custom : LibraryRunner.Kind(profile),
            profile?.RunnerId,
            profile?.WineArch,
            profile?.DllOverridesOrEmpty.Keys.Order(StringComparer.Ordinal).ToArray() ?? [],
            profile?.WrappersOrEmpty ?? [],
            profile?.Executable ?? "",
            profile?.WorkingDirectory,
            profile?.Prefix,
            profile?.Arguments,
            environmentKeys,
            readiness.ExecutableFound,
            readiness.RunnerFound,
            readiness.WorkingDirectoryFound,
            readiness.PrefixFound,
            readiness.Ready,
            profile is null ? readiness.Summary : profileStatus!.Summary,
            next,
            command,
            game.DefaultProfile?.Id,
            profiles,
            game.AddedAt,
            stats?.LastPlayedAt ?? game.LastLaunchedAt,
            stats?.TotalSeconds ?? game.PlaytimeSeconds,
            stats?.SessionCount ?? game.LaunchCount,
            profile?.Id);
    }

    public static LocalLaunchProfileStatus ProfileStatus(LocalLaunchProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var readiness = LibraryRunner.Inspect(profile);
        var command = LibraryRunner.Build(profile, []).Display;
        return new LocalLaunchProfileStatus(
            profile.Id,
            profile.Name,
            profile.RunnerId,
            DisplayRunner(profile.Runner),
            LibraryRunner.Kind(profile),
            profile.WineArch,
            profile.DllOverridesOrEmpty.Keys.Order(StringComparer.Ordinal).ToArray(),
            profile.WrappersOrEmpty,
            profile.Executable,
            profile.WorkingDirectory,
            profile.Prefix,
            profile.Arguments,
            EnvironmentKeys(profile),
            readiness.ExecutableFound,
            readiness.RunnerFound,
            readiness.WorkingDirectoryFound,
            readiness.PrefixFound,
            readiness.Ready,
            profile.IsDefault,
            readiness.Summary,
            command);
    }

    public static string PlayCommand(LocalGame game, LocalLaunchProfile? profile)
    {
        var selected = profile ?? game.DefaultProfile;
        var defaultProfile = game.DefaultProfile;
        var suffix = selected is not null
            && defaultProfile is not null
            && !selected.Id.Equals(defaultProfile.Id, StringComparison.Ordinal)
            ? $" --profile {selected.Id}"
            : "";
        return $"rl library play {game.Id}{suffix} --allow-launch";
    }

    public static string StatusCommand(LocalGame game, LocalLaunchProfile? profile)
    {
        var selected = profile ?? game.DefaultProfile;
        var defaultProfile = game.DefaultProfile;
        var suffix = selected is not null
            && defaultProfile is not null
            && !selected.Id.Equals(defaultProfile.Id, StringComparison.Ordinal)
            ? $" --profile {selected.Id}"
            : "";
        return $"rl library status {game.Id}{suffix}";
    }

    public static string DisplayRunner(string? runner) =>
        string.IsNullOrWhiteSpace(runner)
            || runner.Equals(LibraryRunner.Native, StringComparison.OrdinalIgnoreCase)
            ? "native"
            : runner;

    private static IReadOnlyList<string> EnvironmentKeys(LocalLaunchProfile profile)
    {
        var keys = new SortedSet<string>(
            profile.EnvironmentOrEmpty.Keys, StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(profile.Prefix))
            keys.Add("WINEPREFIX");
        if (!string.IsNullOrWhiteSpace(profile.WineArch))
            keys.Add("WINEARCH");
        if (profile.DllOverridesOrEmpty.Count > 0)
            keys.Add("WINEDLLOVERRIDES");
        return keys.ToArray();
    }

    private static bool Found(string? path) =>
        path is { Length: > 0 } && File.Exists(path);
}

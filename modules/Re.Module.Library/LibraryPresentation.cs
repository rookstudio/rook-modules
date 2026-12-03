using Re.Module.Sdk;
using System.Globalization;
using Re.Product;
using Re.Vocab.Core;

namespace Re.Module.Library;

/// <summary>Turns v2 library records into the shared product result and rich fetch views. The
/// presentation layer owns no store and starts no process, so a status page cannot change state.</summary>
internal static class LibraryPresentation
{
    internal static LocalGameStatus StatusOf(LocalGame game, LocalLaunchProfile? selected = null)
    {
        ArgumentNullException.ThrowIfNull(game);
        var profiles = game.ProfileList
            .Select(ProfileStatus)
            .ToArray();
        var profile = selected ?? game.DefaultProfile;
        var profileStatus = profile is null
            ? null
            : profiles.FirstOrDefault(item => item.Id.Equals(profile.Id, StringComparison.Ordinal));
        var readiness = profile is null
            ? new LocalReadiness(false, false, true, true, false, "No launch profile is configured.")
            : LibraryRunner.Inspect(profile);
        var command = profile is null ? "" : LibraryRunner.Build(profile, []).Display;
        var next = profileStatus is { Ready: true }
            ? PlayCommand(game, profile)
            : null;
        var metadata = game.MetadataOrEmpty;
        var artwork = game.ArtworkOrEmpty;
        var environmentKeys = profile is null
            ? []
            : EnvironmentKeys(profile);
        return new LocalGameStatus(
            game.Id,
            game.Name,
            game.SortName,
            metadata.Year,
            metadata.Developer,
            metadata.Publisher,
            metadata.Platform,
            metadata.Description,
            metadata.GenreList,
            game.Categories ?? [],
            game.Tags ?? [],
            game.Favorite,
            game.Hidden,
            game.Notes,
            artwork.Logo,
            Found(artwork.Logo),
            artwork.Cover,
            Found(artwork.Cover),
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
            game.LastLaunchedAt,
            game.PlaytimeSeconds,
            game.LaunchCount,
            profile?.Id);
    }

    internal static LocalLaunchProfileStatus ProfileStatus(LocalLaunchProfile profile)
    {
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

    internal static LocalGameView ViewOf(LocalGame game)
    {
        // Listing needs only the selected profile's launch readiness. Building a full status here
        // would inspect every profile of every game, which dominates a large library for fields the
        // list never renders.
        var profile = game.DefaultProfile;
        var readiness = profile is null
            ? new LocalReadiness(false, false, true, true, false, "No launch profile is configured.")
            : LibraryRunner.Inspect(profile);
        var metadata = game.MetadataOrEmpty;
        return new LocalGameView(
            game.Id,
            game.Name,
            game.SortName,
            metadata.Year,
            metadata.Developer,
            metadata.Platform,
            metadata.GenreList,
            game.Categories ?? [],
            game.Tags ?? [],
            profile is null ? LibraryRunner.Native : DisplayRunner(profile.Runner),
            profile is null ? LibraryRunnerKinds.Custom : LibraryRunner.Kind(profile),
            game.ProfileList.Count,
            game.Favorite,
            game.Hidden,
            readiness.Ready,
            readiness.Summary,
            game.LastLaunchedAt,
            game.PlaytimeSeconds,
            game.ArtworkOrEmpty.Primary);
    }

    internal static IReadOnlyList<ResultField> StatusFields(LocalGameStatus status)
    {
        var fields = new List<ResultField>
        {
            new("Name", status.Name),
            new("Id", status.Id),
            new("Sort name", status.SortName ?? status.Name),
            new("Year", status.Year?.ToString(CultureInfo.InvariantCulture) ?? "unknown"),
            new("Developer", status.Developer ?? "unknown"),
            new("Publisher", status.Publisher ?? "unknown"),
            new("Platform", status.Platform ?? "unknown"),
            new("Genres", Join(status.Genres)),
            new("Categories", Join(status.Categories)),
            new("Tags", Join(status.Tags)),
            new("Favorite", status.Favorite ? "yes" : "no"),
            new("Hidden", status.Hidden ? "yes" : "no"),
            new("Notes", status.Notes ?? "none"),
            new("Profile", status.SelectedProfileId ?? status.DefaultProfileId ?? "none"),
            new("Default profile", status.DefaultProfileId ?? "none"),
            new("Profiles", status.Profiles.Count == 0
                ? "none"
                : string.Join(", ", status.Profiles.Select(profile => profile.Id))),
            new("Runner", status.Runner),
            new("Executable", HomePath(status.Executable)),
            new("Working dir", HomePath(status.WorkingDirectory) ?? "executable folder"),
            new("Prefix", status.Prefix is null
                ? "none"
                : $"{HomePath(status.Prefix)} ({(status.PrefixFound ? "exists" : "not created")})"),
            new("Logo", status.LogoPath is null
                ? "none"
                : $"{HomePath(status.LogoPath)} ({(status.LogoFound ? "found" : "missing")})"),
            new("Cover", status.CoverPath is null
                ? "none"
                : $"{HomePath(status.CoverPath)} ({(status.CoverFound ? "found" : "missing")})"),
            new("Arguments", status.Arguments ?? "none"),
            new("Environment", Join(status.EnvironmentKeys)),
            new("Ready", status.Ready ? "yes" : "no"),
            new("State", status.Summary),
            new("Command", status.Command),
            new("Playtime", Playtime(status.PlaytimeSeconds)),
            new("Launched", status.LastLaunchedAt is { } launched
                ? $"{launched.ToString("u", CultureInfo.InvariantCulture)} "
                    + $"({status.LaunchCount} times)"
                : "never"),
            new("Added", status.AddedAt is { } added
                ? added.ToString("u", CultureInfo.InvariantCulture)
                : "unknown"),
        };
        if (status.Next is { Length: > 0 } next)
            fields.Add(new ResultField("Next", next));
        return fields;
    }

    internal static FetchView StatusView(LocalGameStatus status)
    {
        var sections = new List<FetchSection>
        {
            new(
                "Catalogue",
                [
                    ProductPresentation.Fact(FetchIcon.Info, "Year", Year(status.Year),
                        Emphasis.Muted),
                    ProductPresentation.Fact(FetchIcon.Info, "Developer",
                        status.Developer ?? "unknown", Emphasis.Muted),
                    ProductPresentation.Fact(FetchIcon.Info, "Publisher",
                        status.Publisher ?? "unknown", Emphasis.Muted),
                    ProductPresentation.Fact(FetchIcon.Target, "Platform",
                        status.Platform ?? "unknown", Emphasis.Info),
                    ProductPresentation.Fact(FetchIcon.Info, "Genres", Join(status.Genres),
                        Emphasis.Muted),
                    ProductPresentation.Fact(FetchIcon.Info, "Categories",
                        Join(status.Categories), Emphasis.Muted),
                    ProductPresentation.Fact(FetchIcon.Info, "Tags", Join(status.Tags),
                        Emphasis.Muted),
                    ProductPresentation.Fact(
                        FetchIcon.State,
                        "Favorite / hidden",
                        $"{(status.Favorite ? "favorite" : "not favorite")} / "
                        + $"{(status.Hidden ? "hidden" : "visible")}",
                        status.Favorite ? Emphasis.Positive : Emphasis.Muted),
                ]),
            new(
                "Launch",
                [
                    ProductPresentation.Fact(FetchIcon.Target, "Profile",
                        status.SelectedProfileId ?? status.DefaultProfileId ?? "none",
                        Emphasis.Info),
                    ProductPresentation.Fact(FetchIcon.Target, "Runner",
                        $"{status.RunnerKind} · {status.RunnerId ?? status.Runner}", Emphasis.Info),
                    ProductPresentation.Fact(FetchIcon.Play, "Command", status.Command),
                    ProductPresentation.Fact(FetchIcon.Key, "DLL overrides",
                        Join(status.DllOverrides)),
                    ProductPresentation.Fact(FetchIcon.Key, "Wrappers", Join(status.Wrappers)),
                    ProductPresentation.Fact(FetchIcon.Key, "Environment",
                        Join(status.EnvironmentKeys)),
                    ProductPresentation.Fact(FetchIcon.Clock, "Last launch",
                        status.LastLaunchedAt is { } launched
                            ? launched.ToString("u", CultureInfo.InvariantCulture)
                            : "never"),
                    ProductPresentation.Fact(FetchIcon.Clock, "Playtime",
                        Playtime(status.PlaytimeSeconds), Emphasis.Muted),
                ]),
            new(
                "Files",
                [
                    ProductPresentation.Fact(
                        FetchIcon.Path, "Executable", HomePath(status.Executable),
                        status.ExecutableFound ? Emphasis.Neutral : Emphasis.Negative),
                    ProductPresentation.Fact(
                        FetchIcon.Data, "Work dir",
                        HomePath(status.WorkingDirectory) ?? "executable folder",
                        status.WorkingDirectoryFound ? Emphasis.Neutral : Emphasis.Negative),
                    ProductPresentation.Fact(
                        FetchIcon.Data, "Prefix",
                        status.Prefix is null ? "none" : HomePath(status.Prefix),
                        status.Prefix is null || status.PrefixFound
                            ? Emphasis.Muted
                            : Emphasis.Warning),
                    ProductPresentation.Fact(
                        FetchIcon.State, "Ready", status.Ready ? "yes" : "no",
                        status.Ready ? Emphasis.Positive : Emphasis.Warning),
                ]),
        };
        if (status.Notes is { Length: > 0 } notes)
            sections.Add(new FetchSection(
                "Notes",
                [ProductPresentation.Fact(FetchIcon.Info, "Notes", notes, Emphasis.Muted)]));
        return ProductPresentation.Fetch(
            $"{status.Name} @ local",
            new FetchEmblem(status.Name, "library:" + status.Id),
            sections,
            status.Next,
            ImageArt.FromFile(status.LogoPath ?? status.CoverPath));
    }

    internal static PresentationView ListView(IReadOnlyList<LocalGameView> games)
    {
        var rows = games.Select(game => new[]
        {
            ProductPresentation.Cell(game.Id, Emphasis.Muted),
            ProductPresentation.Cell(game.Name),
            ProductPresentation.Cell(
                game.Year?.ToString(CultureInfo.InvariantCulture) ?? "—", Emphasis.Muted),
            ProductPresentation.Cell(game.RunnerKind, Emphasis.Info),
            ProductPresentation.Cell(Playtime(game.PlaytimeSeconds), Emphasis.Muted),
            ProductPresentation.Cell(
                Flags(game),
                game.Favorite ? Emphasis.Positive : Emphasis.Muted),
            ProductPresentation.Cell(
                game.Ready ? "ready" : game.Summary,
                game.Ready ? Emphasis.Positive : Emphasis.Warning),
        }).ToArray();
        return ProductPresentation.Table(
            "Local games",
            ["Id", "Game", "Year", "Kind", "Playtime", "Flags", "State"],
            rows);
    }

    internal static IReadOnlyList<ResultField> ListFields(
        IReadOnlyList<LocalGameView> games,
        int total)
    {
        var ready = games.Count(game => game.Ready);
        var fields = new List<ResultField>
        {
            new("Games", games.Count.ToString(CultureInfo.InvariantCulture)),
            new("Total", total.ToString(CultureInfo.InvariantCulture)),
            new("Ready", ready.ToString(CultureInfo.InvariantCulture)),
        };
        if (games.Count == 0)
            fields.Add(new ResultField("Local games", "No local games match this list."));
        return fields;
    }

    internal static string PlayCommand(LocalGame game, LocalLaunchProfile? profile)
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

    internal static string StatusCommand(LocalGame game, LocalLaunchProfile? profile)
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

    internal static string MissingCode(LocalReadiness readiness) =>
        !readiness.ExecutableFound
            ? LocalGameErrors.ExecutableMissing
            : !readiness.RunnerFound
                ? LocalGameErrors.RunnerMissing
                : LocalGameErrors.WorkingDirectoryMissing;

    internal static string? HomePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return path;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(home))
            return path;
        home = Path.TrimEndingDirectorySeparator(home);
        if (path.Equals(home, StringComparison.Ordinal))
            return "~";
        var prefix = home + Path.DirectorySeparatorChar;
        return path.StartsWith(prefix, StringComparison.Ordinal)
            ? "~" + path[home.Length..]
            : path;
    }

    internal static string Playtime(long seconds)
    {
        if (seconds <= 0)
            return "never";
        var duration = TimeSpan.FromSeconds(seconds);
        if (duration.TotalHours >= 1)
            return $"{(int)duration.TotalHours}h {duration.Minutes:00}m";
        return $"{duration.Minutes}m";
    }

    internal static string DisplayRunner(string? runner) =>
        string.IsNullOrWhiteSpace(runner)
            || runner.Equals(LibraryRunner.Native, StringComparison.OrdinalIgnoreCase)
            ? "native"
            : runner;

    internal static string Join(IReadOnlyList<string> values) =>
        values.Count == 0 ? "none" : string.Join(", ", values);

    private static string Flags(LocalGameView game)
    {
        if (!game.Favorite && !game.Hidden)
            return "—";
        return string.Join(" ", new[]
        {
            game.Favorite ? "★" : null,
            game.Hidden ? "hidden" : null,
        }.Where(value => value is not null));
    }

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

    private static string Year(int? year) =>
        year?.ToString(CultureInfo.InvariantCulture) ?? "unknown";
}

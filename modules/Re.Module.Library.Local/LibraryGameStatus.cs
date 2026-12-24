using System.Globalization;
using Re.Product;
using Re.Vocab.Core;

namespace Re.Module.Library.Local;

/// <summary>One local recipe as a platform game contribution. The recipe stays library-owned,
/// but it publishes the same <see cref="GameStatus"/> shape every game module does: readiness,
/// install state, profiles as <see cref="GameTarget"/> rows, and the facts a catalog renders
/// without knowing what a local recipe is.</summary>
internal sealed class LibraryGameStatus(
    LibraryRecipeStore repository,
    string id,
    string displayName) : IGameStatus
{
    internal const string IdPrefix = "library:";
    internal const string LaunchKind = "library:recipe";

    private static readonly GameCapabilities DeclaredCapabilities = new()
    {
        ContributesInstances = false,
        UsesAccounts = false,
        HasMods = false,
        ManagesInstall = false,
        // The shared launch workflow starts and supervises the exact recipe process.
        CanLaunch = true,
        SupervisesProcess = true,
        ExternalStores = [],
    };

    /// <inheritdoc />
    public string Id => IdPrefix + id;

    /// <inheritdoc />
    public string DisplayName => displayName;

    /// <inheritdoc />
    public async Task<GameStatus> InspectAsync(CancellationToken ct = default)
    {
        var game = await repository.GetAsync(id, ct).ConfigureAwait(false);
        if (game is null)
        {
            return new GameStatus(
                Id,
                DisplayName,
                false,
                "The library entry was removed; restart the launcher to refresh the card.",
                [],
                null)
            {
                Capabilities = DeclaredCapabilities,
                Source = GameCardSources.Local,
                Kind = "local",
                InstallState = LauncherGameInstallState.Unavailable,
                Facts = FactsOf(id, displayName, null, null),
            };
        }

        var profile = game.DefaultProfile;
        if (profile is null)
        {
            return new GameStatus(
                Id,
                game.Name,
                false,
                "The library entry has no launch profile.",
                [new ReadinessStep("Recipe", false, $"rl library status {id}")],
                $"rl library status {id}")
            {
                Capabilities = DeclaredCapabilities,
                Source = GameCardSources.Local,
                Kind = "local",
                InstallState = LauncherGameInstallState.FilesCorrupt,
                InstallDetail = "no launch profile",
                Facts = FactsOf(id, game.Name, game, null),
            };
        }

        var readiness = LibraryRunner.Inspect(profile);
        var next = readiness.Ready
            ? LibraryPresentation.PlayCommand(game, profile)
            : LibraryPresentation.StatusCommand(game, profile);
        var steps = new List<ReadinessStep>(3)
        {
            new("Recipe", true, null),
            new("Files", readiness.Ready, readiness.Ready
                ? null
                : LibraryPresentation.StatusCommand(game, profile)),
            new("Ready to play", readiness.Ready, readiness.Ready ? null : next),
        };
        var artwork = game.ArtworkOrEmpty;
        var logo = Existing(artwork.Logo);
        var backdrop = Existing(artwork.Hero) ?? Existing(artwork.Banner);
        var cover = Existing(artwork.Cover);
        var icon = Existing(artwork.Icon);
        var image = cover ?? backdrop ?? icon;
        var imageRole = cover is null && backdrop is null && icon is not null
            ? ImageRole.Icon
            : ImageRole.Emblem;
        return new GameStatus(
            Id,
            game.Name,
            readiness.Ready,
            readiness.Summary,
            steps,
            next)
        {
            Targets = game.ProfileList
                .Select(profileItem => TargetOf(game, profileItem))
                .ToArray(),
            SelectedInstanceId = game.DefaultProfile?.Id,
            Capabilities = DeclaredCapabilities,
            Source = GameCardSources.Local,
            Kind = "local",
            InstallState = readiness.Ready
                ? LauncherGameInstallState.Installed
                : LauncherGameInstallState.NotInstalled,
            InstallDetail = $"{LibraryPresentation.DisplayRunner(profile.Runner)} · "
                + DisplayNameOf(profile.Executable),
            InstallEvidence = new LauncherGameInstallEvidence("local", null, null),
            Image = image is null ? null : new ImageRef(imageRole, image),
            Branding = logo is null && backdrop is null ? null : new GameBranding
            {
                Logo = logo is null ? null : new(ImageRole.Emblem, logo),
                Backdrop = backdrop is null ? null : new(ImageRole.Generic, backdrop),
            },
            Facts = FactsOf(id, game.Name, game, profile, image),
        };

        static string? Existing(string? path) => File.Exists(path) ? path : null;
    }

    private static GameTarget TargetOf(LocalGame game, LocalLaunchProfile profile)
    {
        var readiness = LibraryRunner.Inspect(profile);
        var facts = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["launch.kind"] = LaunchKind,
            ["launch.subject"] = $"{game.Id}@{profile.Id}",
        };
        if (!readiness.Ready)
            facts["readiness.code"] = LibraryPresentation.MissingCode(readiness);
        return new GameTarget(
            IdPrefix + game.Id,
            game.Name,
            profile.Id,
            profile.Name,
            GameTargetKind.Profile,
            GameTargetIsolation.Isolated,
            Version: null,
            ContentCount: 0,
            Active: ReferenceEquals(profile, game.DefaultProfile)
                || profile.Id.Equals(game.DefaultProfile?.Id, StringComparison.Ordinal),
            Installed: readiness.Ready)
        {
            Detail = readiness.Summary,
            Facts = facts,
            Capabilities = [GameTargetCapabilities.Launch],
            Rules = new GameTargetRules(
                CanSelect: true,
                CanCreate: false,
                CanDelete: false),
        };
    }

    private static IReadOnlyDictionary<string, string> FactsOf(
        string id,
        string name,
        LocalGame? game,
        LocalLaunchProfile? profile,
        string? artworkPath = null)
    {
        var facts = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["source"] = "local",
            ["kind"] = "local",
            ["launch.kind"] = LaunchKind,
            ["launch.subject"] = id,
        };
        if (game is null)
            return facts;

        var metadata = game.MetadataOrEmpty;
        facts["runner"] = profile is null
            ? LibraryRunner.Native
            : LibraryPresentation.DisplayRunner(profile.Runner);
        if (profile is not null)
        {
            var readiness = LibraryRunner.Inspect(profile);
            if (!readiness.Ready)
                facts["readiness.code"] = LibraryPresentation.MissingCode(readiness);
        }
        facts["runnerKind"] = profile is null
            ? LibraryRunnerKinds.Custom
            : LibraryRunner.Kind(profile);
        facts["profileCount"] = game.ProfileList.Count
            .ToString(CultureInfo.InvariantCulture);
        facts["launchCount"] = game.LaunchCount
            .ToString(CultureInfo.InvariantCulture);
        facts["favorite"] = game.Favorite.ToString(CultureInfo.InvariantCulture);
        facts["hidden"] = game.Hidden.ToString(CultureInfo.InvariantCulture);
        facts["playtimeSeconds"] = game.PlaytimeSeconds
            .ToString(CultureInfo.InvariantCulture);
        if (game.SortName is { Length: > 0 } sortName)
            facts["sortName"] = sortName;
        if (metadata.Year is { } year)
            facts["year"] = year.ToString(CultureInfo.InvariantCulture);
        if (metadata.Developer is { Length: > 0 } developer)
            facts["developer"] = developer;
        if (metadata.Platform is { Length: > 0 } platform)
            facts["platform"] = platform;
        if (metadata.GenreList.Count > 0)
            facts["genres"] = string.Join('\u001f', metadata.GenreList);
        if (game.Categories is { Count: > 0 } categories)
            facts["categories"] = string.Join('\u001f', categories);
        if (game.Tags is { Count: > 0 } tags)
            facts["tags"] = string.Join('\u001f', tags);
        if (game.Notes is { Length: > 0 } notes)
            facts["notes"] = notes;
        if (artworkPath is { Length: > 0 } image)
            facts["artwork"] = image;
        if (game.AddedAt is { } addedAt)
            facts["addedAt"] = addedAt.ToString("O", CultureInfo.InvariantCulture);
        if (game.LastLaunchedAt is { } launchedAt)
            facts["lastLaunchedAt"] = launchedAt.ToString("O", CultureInfo.InvariantCulture);
        return facts;
    }

    private static string DisplayNameOf(string executable)
    {
        var name = Path.GetFileName(executable);
        return string.IsNullOrWhiteSpace(name) ? executable : name;
    }
}

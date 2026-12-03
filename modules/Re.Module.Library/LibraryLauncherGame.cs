using Re.Product;
using Re.Vocab.Core;

namespace Re.Module.Library;

/// <summary>One local game as a home-screen card. The launcher owns the recipe and starts the
/// process, but it does not install, update or supervise the game.</summary>
internal sealed class LibraryLauncherGame(
    LibraryRepository repository,
    string id,
    string displayName) : ILauncherGame
{
    internal const string IdPrefix = "library:";

    private static readonly LauncherGameCapabilities GameCapabilities = new()
    {
        ContributesInstances = false,
        UsesAccounts = false,
        HasMods = false,
        ManagesInstall = false,
        ManagesLaunch = true,
    };

    /// <inheritdoc />
    public string Id => IdPrefix + id;

    /// <inheritdoc />
    public string DisplayName => displayName;

    /// <inheritdoc />
    public async Task<LauncherGameState> InspectGameAsync(CancellationToken ct = default)
    {
        var game = await repository.GetAsync(id, ct).ConfigureAwait(false);
        if (game is null)
        {
            return new LauncherGameState(
                Id,
                DisplayName,
                Ready: false,
                "The library entry was removed; restart the launcher to refresh the card.",
                Next: null,
                Steps: [],
                SelectedAccountId: null,
                SelectedInstanceId: null,
                Instances: [])
            {
                Capabilities = GameCapabilities,
                InstallState = LauncherGameInstallState.Unavailable,
            };
        }

        var profile = game.DefaultProfile;
        if (profile is null)
        {
            return new LauncherGameState(
                Id,
                game.Name,
                Ready: false,
                "The library entry has no launch profile.",
                Next: $"rl library status {id}",
                Steps: [new LauncherStepView("Recipe", false, $"rl library status {id}")],
                SelectedAccountId: null,
                SelectedInstanceId: null,
                Instances: [])
            {
                Capabilities = GameCapabilities,
                InstallState = LauncherGameInstallState.FilesCorrupt,
                InstallDetail = "no launch profile",
            };
        }

        var readiness = LibraryRunner.Inspect(profile);
        var next = readiness.Ready
            ? LibraryPresentation.PlayCommand(game, profile)
            : LibraryPresentation.StatusCommand(game, profile);
        var steps = new List<LauncherStepView>(3)
        {
            new("Recipe", true, null),
            new("Files", readiness.Ready, readiness.Ready
                ? null
                : LibraryPresentation.StatusCommand(game, profile)),
            new("Ready to play", readiness.Ready, readiness.Ready ? null : next),
        };
        var artwork = game.ArtworkOrEmpty;
        var image = new[] { artwork.Logo, artwork.Cover, artwork.Banner, artwork.Hero, artwork.Icon }
            .FirstOrDefault(path => path is { Length: > 0 } && File.Exists(path));
        return new LauncherGameState(
            Id,
            game.Name,
            readiness.Ready,
            readiness.Summary,
            next,
            steps,
            SelectedAccountId: null,
            SelectedInstanceId: null,
            Instances: [])
        {
            Capabilities = GameCapabilities,
            InstallState = readiness.Ready
                ? LauncherGameInstallState.Installed
                : LauncherGameInstallState.NotInstalled,
            InstallDetail = $"{LibraryPresentation.DisplayRunner(profile.Runner)} · "
                + DisplayNameOf(profile.Executable),
            InstallEvidence = new LauncherGameInstallEvidence("local", null, null),
            Image = image is null ? null : new ImageRef(ImageRole.Emblem, image),
        };
    }

    private static string DisplayNameOf(string executable)
    {
        var name = Path.GetFileName(executable);
        return string.IsNullOrWhiteSpace(name) ? executable : name;
    }
}

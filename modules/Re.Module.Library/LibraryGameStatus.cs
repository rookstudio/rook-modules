using Re.Application.Operations;
using Re.Product;
using Re.Vocab.Core;

namespace Re.Module.Library;

/// <summary>One local game as a home-screen card. The launcher owns the recipe and supervises a
/// daemon-owned process when the daemon is available; install and update stay external. The game's
/// named launch profiles stay game-owned, so the card contributes no platform instances.</summary>
internal sealed class LibraryGameStatus(
    LibraryRepository repository,
    DaemonGateway? daemon,
    string id,
    string displayName) : IGameStatus
{
    internal const string IdPrefix = "library:";

    private static readonly GameCapabilities DeclaredCapabilities = new()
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
                InstallState = LauncherGameInstallState.Unavailable,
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
                InstallState = LauncherGameInstallState.FilesCorrupt,
                InstallDetail = "no launch profile",
            };
        }

        var readiness = LibraryRunner.Inspect(profile);
        var daemonReady = daemon is null || await daemon.IsRunningAsync(ct).ConfigureAwait(false);
        var next = readiness.Ready
            ? daemonReady
                ? LibraryPresentation.PlayCommand(game, profile)
                : "rl daemon start"
            : LibraryPresentation.StatusCommand(game, profile);
        var steps = new List<ReadinessStep>(4)
        {
            new("Recipe", true, null),
            new("Files", readiness.Ready, readiness.Ready
                ? null
                : LibraryPresentation.StatusCommand(game, profile)),
        };
        if (readiness.Ready && daemon is not null)
        {
            steps.Add(new ReadinessStep(
                "Daemon", daemonReady, daemonReady ? null : "rl daemon start"));
        }
        steps.Add(new ReadinessStep("Ready to play", readiness.Ready,
            readiness.Ready ? null : next));
        var artwork = game.ArtworkOrEmpty;
        var image = new[] { artwork.Logo, artwork.Cover, artwork.Banner, artwork.Hero, artwork.Icon }
            .FirstOrDefault(path => path is { Length: > 0 } && File.Exists(path));
        return new GameStatus(
            Id,
            game.Name,
            readiness.Ready,
            readiness.Ready && !daemonReady
                ? readiness.Summary + " Start the daemon for supervised play."
                : readiness.Summary,
            steps,
            next)
        {
            Capabilities = DeclaredCapabilities,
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

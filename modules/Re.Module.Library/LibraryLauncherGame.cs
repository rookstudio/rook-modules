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

        var readiness = LibraryRunner.Inspect(game);
        var next = readiness.Ready
            ? $"rl library play {id} --allow-launch"
            : $"rl library status {id}";
        var steps = new List<LauncherStepView>(3)
        {
            new("Recipe", true, null),
            new("Files", readiness.Ready, readiness.Ready ? null : $"rl library status {id}"),
            new("Ready to play", readiness.Ready, readiness.Ready ? null : next),
        };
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
            InstallDetail = $"{game.Runner} · {DisplayNameOf(game.Executable)}",
            InstallEvidence = new LauncherGameInstallEvidence("local", null, null),
            Image = game.LogoPath is { Length: > 0 } logo && File.Exists(logo)
                ? new ImageRef(ImageRole.Emblem, logo)
                : null,
        };
    }

    private static string DisplayNameOf(string executable)
    {
        var name = Path.GetFileName(executable);
        return string.IsNullOrWhiteSpace(name) ? executable : name;
    }
}

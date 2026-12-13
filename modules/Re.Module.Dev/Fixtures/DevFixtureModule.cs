using Re.Abi;
using Re.Module.Sdk;
using Re.Product;
using Re.Vocab.Core;

[assembly: LauncherModuleContract(ModuleContract.Version)]

namespace Re.Module.Dev.Fixtures;

/// <summary>A real module loaded by the production loader only in a developer profile. It has its
/// own assembly and manifest, so the fixture never collides with the dev tool's assembly.</summary>
public sealed class DevFixtureModule : ILauncherModule
{
    /// <inheritdoc />
    public string Id => "dev.fixture";

    /// <inheritdoc />
    public IReadOnlyList<ModuleCommandGroup> Groups => [];

    /// <inheritdoc />
    public void Register(IModuleBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.AddGame(new DevFixtureGame());
    }
}

internal sealed class DevFixtureGame : IGameStatus
{
    public string Id => "fixture:fake-game";

    public string DisplayName => "Fixture Game";

    public Task<GameStatus> InspectAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(new GameStatus(
            Id,
            DisplayName,
            Ready: true,
            Summary: "Deterministic development fixture; no game files are touched.",
            Steps: [new ReadinessStep("Fixture installed", true, null)],
            Next: "fixture")
        {
            InstallState = LauncherGameInstallState.Installed,
            InstallDetail = "dev fixture",
            Facts = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["fixture"] = "fake-game",
            },
        });
    }
}

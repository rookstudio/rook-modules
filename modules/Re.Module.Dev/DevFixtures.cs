using Re.Abi;
using Re.Module.Sdk;
using Re.Product;
using Re.Vocab.Core;

namespace Re.Module.Dev;

/// <summary>A real module loaded by the production loader only in a developer profile. It lives in
/// the dev package but has its own manifest and entry point, so a fixture goes through the same
/// manifest, trust, discovery and composition path as an installed module.</summary>
public sealed class DevFixtureModule : ILauncherModule
{
    /// <inheritdoc />
    public string Id => DevFixtures.ModuleId;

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

internal static class DevFixtures
{
    public const string ModuleId = "dev.fixture";
    public const string FakeGame = "fake-game";
    public const string ManifestFile = "module.json";

    public static IReadOnlyList<string> Available => [FakeGame];

    public static bool TryNormalize(string name, out string normalized)
    {
        normalized = name.Trim().ToLowerInvariant();
        if (normalized is "game" or "fixture" or "fake")
            normalized = FakeGame;
        return normalized == FakeGame;
    }

    public static string ModuleRoot(string productData) =>
        Path.Combine(productData, "user-modules", ModuleId);

    public static bool IsInstalled(string productData) =>
        File.Exists(Path.Combine(ModuleRoot(productData), ManifestFile));
}

using Re.Abi;
using Re.Accounts;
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
    public void Configure(IModuleConfiguration builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.AddGame(new DevFixtureGame());
        builder.AddAccountProvider(new DevFixtureAccountProvider());
    }
}

internal sealed class DevFixtureGame
    : IGameStatus, IContentGame, IContentConflictKindSource, IGameVersions, IGameUpdate, IGameVerify
{
    public string Id => "fixture:fake-game";

    public string GameId => Id;

    public ContentConflictKindMap ConflictKindMap => ContentConflictKindMap.Default;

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
            Capabilities = new GameCapabilities { HasMods = true },
        });
    }

    public Task<IReadOnlyList<ContentProfile>> ListProfilesAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<ContentProfile>>([]);
    }

    public Task<IReadOnlyList<ContentPackage>> SearchAsync(
        ContentQuery query, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        IReadOnlyList<ContentPackage> packages =
        [
            new ContentPackage(
                "fixture:package",
                "Fixture Package",
                "fixture",
                Version: "1.0.0",
                Source: "fixture",
                Summary: "Deterministic content result; no files are downloaded."),
        ];
        return Task.FromResult(packages);
    }

    public Task<ContentResolution> ResolveAsync(
        ContentPlanRequest request, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        IReadOnlyList<ContentPackage> packages =
        [
            new ContentPackage(
                "fixture:package",
                "Fixture Package",
                "fixture",
                Version: "1.0.0",
                Source: "fixture",
                Summary: "Deterministic content result; no files are downloaded."),
        ];
        return Task.FromResult(new ContentResolution(
            true, packages, Next: "fixture content is read-only"));
    }

    public Task<IReadOnlyList<GameVersionInfo>> ListAsync(
        string? instanceId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        IReadOnlyList<GameVersionInfo> versions =
        [
            new(
                "1.0.0",
                Channel: "fixture",
                Label: "Fixture build",
                Installed: true,
                SizeBytes: 0,
                Source: "fixture"),
            new(
                "0.9.0",
                Channel: "fixture",
                Label: "Previous fixture build",
                SizeBytes: 0,
                Source: "fixture"),
        ];
        return Task.FromResult(versions);
    }

    public bool RequiresCurrentVersion => false;

    public Task<GameUpdateCheck> CheckAsync(
        string? instanceId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(new GameUpdateCheck(
            Id,
            instanceId,
            InstalledVersion: "1.0.0",
            AvailableVersion: "1.0.0",
            Available: false,
            Mandatory: false,
            Summary: "The fixture install is current."));
    }

    public Task<GameUpdateResult> ApplyAsync(
        GameUpdateRequest request,
        IProgress<GameUpdateProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();
        progress?.Report(new GameUpdateProgress("fixture", Done: 1, Total: 1, Fraction: 1));
        return Task.FromResult(new GameUpdateResult(
            Id,
            request.InstanceId,
            Updated: false,
            FromVersion: "1.0.0",
            ToVersion: "1.0.0",
            Summary: "The fixture has no install to update."));
    }

    public Task<GameVerifyResult> VerifyAsync(
        string? instanceId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(Result(instanceId));
    }

    public Task<GameVerifyResult> RepairAsync(
        GameRepairRequest request,
        IProgress<GameUpdateProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();
        progress?.Report(new GameUpdateProgress("fixture", Done: 1, Total: 1, Fraction: 1));
        return Task.FromResult(Result(request.InstanceId));
    }

    private GameVerifyResult Result(string? instanceId) =>
        new(
            Id,
            instanceId,
            Complete: true,
            Checked: 1,
            Missing: 0,
            Repaired: 0,
            Summary: "The fixture declares no game files to verify.")
        {
            ChecksKind = "presence",
            Warnings = ["The fixture is intentionally empty."],
        };
}


internal sealed class DevFixtureAccountProvider : IAccountProvider
{
    public string Id => "fixture";

    public string DisplayName => "Fixture Account";

    public IReadOnlyCollection<string> Capabilities => ["fixture"];

    public Task<AccountLoginResult> LoginAsync(
        AccountLoginRequest request, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(Result());
    }

    public Task<AccountLoginResult> RefreshAsync(
        Account account, AccountCredential current, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(current);
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(Result());
    }

    private static AccountLoginResult Result() =>
        new(
            new AccountDraft("fixture-user", "Fixture User", ProfileId: "fixture-profile"),
            new AccountCredential { AccessToken = "fixture-token" });
}

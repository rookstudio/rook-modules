using Re.Steam;

namespace Re.Module.Proton;

/// <summary>Plans and applies one app's Steam launch-option string. The shared Steam writer owns
/// the user config format, backup and atomic write; this service owns app validation, the
/// Steam-closed guard and the post-write verification.</summary>
internal sealed class ProtonLaunchOptionsService(Func<SteamEnvironment?> steamProvider)
{
    private SteamEnvironment? ResolveSteam() => steamProvider();

    public ProtonLaunchOptionsResult Read(uint appId, string? userId = null)
    {
        var (app, change) = PlanRead(appId, userId);
        return Result(
            app,
            change,
            preview: false,
            change.Before is null ? "No launch options are set." : "Current launch options.");
    }

    public ProtonLaunchOptionsResult Preview(uint appId, string? options, string? userId = null)
    {
        var (app, change) = Plan(appId, options, userId);
        return Result(app, change, preview: true);
    }

    public ProtonLaunchOptionsResult Apply(uint appId, string? options, string? userId = null)
    {
        var steam = ResolveSteam();
        if (steam is null)
            throw new InvalidOperationException("Steam was not found; launch options cannot be edited.");
        if (steam.ClientState.Running)
        {
            throw new InvalidOperationException(
                "Steam is running. Close Steam before changing launch options; "
                + "it rewrites localconfig.vdf on exit.");
        }

        var (app, change) = Plan(appId, options, userId);
        if (!change.Changed)
            return Result(app, change with { BackupPath = null }, preview: false);

        var applied = SteamLaunchOptions.Apply(steam.Root, appId, options, userId);
        var after = SteamLaunchOptions.Read(steam.Root, appId, userId);
        if (!string.Equals(
                after.Before,
                Normalize(options),
                StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "Steam's localconfig.vdf was written but did not read back the requested "
                + "launch options. Restore "
                + (applied.BackupPath ?? "the localconfig.vdf backup") + ".");
        }

        return Result(app, applied, preview: false);
    }

    private (SteamApp App, SteamLaunchOptionsChange Change) PlanRead(uint appId, string? userId)
    {
        var steam = ResolveSteam();
        if (steam is null)
            throw new InvalidOperationException(
                "Steam was not found; launch options cannot be read.");
        var app = steam.FindApp(appId)
            ?? throw new InvalidOperationException($"Steam app {appId} has no manifest on this machine.");
        return (app, SteamLaunchOptions.Read(steam.Root, appId, userId));
    }

    private (SteamApp App, SteamLaunchOptionsChange Change) Plan(uint appId, string? options, string? userId)
    {
        var steam = ResolveSteam();
        if (steam is null)
            throw new InvalidOperationException(
                "Steam was not found; launch options cannot be edited.");
        var app = steam.FindApp(appId)
            ?? throw new InvalidOperationException($"Steam app {appId} has no manifest on this machine.");
        return (app, SteamLaunchOptions.Preview(steam.Root, appId, options, userId));
    }

    private static ProtonLaunchOptionsResult Result(
        SteamApp app,
        SteamLaunchOptionsChange change,
        bool preview,
        string? detail = null)
    {
        var (tokens, warnings) = ProtonLaunchOptionSyntax.Analyze(change.After);
        return new(
            app.AppId,
            change.UserId,
            change.Before,
            change.After,
            change.Changed,
            change.Path,
            change.BackupPath,
            preview,
            detail
                ?? (preview
                    ? "Preview only. Re-run with --yes to write localconfig.vdf."
                    : change.Changed
                        ? "Launch options written; Steam will use them on the next launch."
                        : "Launch options already match; nothing was written."),
            tokens,
            warnings,
            ProtonLaunchOptionSyntax.CommandPreview(change.After));
    }

    private static string? Normalize(string? options) =>
        string.IsNullOrWhiteSpace(options) ? null : options.Trim();
}

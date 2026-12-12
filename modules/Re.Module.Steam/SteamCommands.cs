using Re.Abi;
using Re.Contracts.Commands;
using Re.Product;

namespace Re.Module.Steam;

/// <summary>Steam use cases exposed to the <c>rl steam</c> surface. The module knows nothing about
/// a specific game; every operation takes the app id or an installed name.</summary>
public interface ISteamOperations : IProductOperations;

/// <summary>Lists the apps Steam has manifests for on this machine.</summary>
[Command("re.product/steam.list", Summary = "List Steam apps",
    PayloadType = "SteamAppList",
    Examples = new[] { "rl steam list" })]
public sealed class SteamListCommand(ISteamOperations service)
    : ProductCommand<ISteamOperations, SteamListInput>(service, "steam.list");

/// <summary>Input for the library listing.</summary>
public sealed record SteamListInput(
    [property: Flag("--all", help:
        "Include Steam runtimes, tools and manifests Steam marks uninstalled.")]
    bool All = false);

/// <summary>Shows one Steam app's local state and launch configuration.</summary>
[Command("re.product/steam.status", Summary = "Show a Steam game",
    PayloadType = "SteamAppStatus",
    Examples = new[] { "rl steam status 105600", "rl steam status Terraria" })]
public sealed class SteamStatusCommand(ISteamOperations service)
    : ProductCommand<ISteamOperations, SteamStatusInput>(service, "steam.status");

/// <summary>Input for one app's status.</summary>
public sealed record SteamStatusInput(
    [property: Argument("app", help: "Steam app id or an installed game name.")]
    string App);

/// <summary>Lists the Workshop items Steam recorded for an app, optionally measuring each item
/// directory against Steam's recorded size.</summary>
[Command("re.product/steam.workshop", Summary = "Inspect Steam Workshop content",
    PayloadType = "SteamWorkshopView", Execution = CommandExecution.ReadOnly,
    Description =
        "Reads Steam's appworkshop manifest for one app. Without --verify it only lists the recorded "
        + "items; with --verify it walks every item directory and reports complete, incomplete, "
        + "missing or extra content. A same-size change is invisible because this is not a hash.",
    Examples = new[] { "rl steam workshop 294100", "rl steam workshop 294100 --verify" })]
public sealed class SteamWorkshopCommand(ISteamOperations service)
    : ProductCommand<ISteamOperations, SteamWorkshopInput>(service, "steam.workshop");

/// <summary>Input for the Workshop listing.</summary>
public sealed record SteamWorkshopInput(
    [property: Argument("app", help: "Steam app id or an installed game name.")]
    string App,
    [property: Flag("--verify", help:
        "Walk each recorded item directory and compare its bytes with Steam's recorded size.")]
    bool Verify = false);

/// <summary>Opens Steam's direct-install deep link for an app.</summary>
[Command("re.product/steam.install", Summary = "Install a Steam game",
    Execution = CommandExecution.ExternalHandoff,
    Description =
        "Steam owns the download, its queue and updates. This opens Steam's direct-install deep "
        + "link; use 'rl steam status <app>' to see when the manifest reports the app installed.",
    Examples = new[] { "rl steam install 105600 --allow-launch" })]
public sealed class SteamInstallCommand(ISteamOperations service)
    : ProductCommand<ISteamOperations, SteamInstallInput>(service, "steam.install");

/// <summary>Input for the Steam install request.</summary>
public sealed record SteamInstallInput(
    [property: Argument("app", help: "Steam app id or an installed game name.")]
    string App,
    [property: Flag("--allow-launch", help:
        "Actually open Steam's install deep link; without it the command only describes the "
        + "request.", Effect = ParamEffect.Process)]
    bool AllowLaunch = false);

/// <summary>Asks the running Steam client to start an installed app.</summary>
[Command("re.product/steam.play", Summary = "Play a Steam game",
    Execution = CommandExecution.ExternalHandoff,
    Description =
        "Asks Steam to start the app with its own compatibility tool, launch options and session. "
        + "The command returns when Steam accepts the request, not when the game finishes loading.",
    Examples = new[]
    {
        "rl steam play 105600 --allow-launch",
        "rl steam play 105600 --allow-launch --args \"-windowed\"",
    })]
public sealed class SteamPlayCommand(ISteamOperations service)
    : ProductCommand<ISteamOperations, SteamPlayInput>(service, "steam.play");

/// <summary>Input for Play.</summary>
public sealed record SteamPlayInput(
    [property: Argument("app", help: "Steam app id or an installed game name.")]
    string App,
    [property: Flag("--allow-launch", help:
        "Actually ask Steam to start the game; without it the command describes the request.",
        Effect = ParamEffect.Process)]
    bool AllowLaunch = false,
    [property: Option("--args", help:
        "Extra game arguments, space-separated. Quote the whole value.")]
    string? Args = null);

/// <summary>Shows local Steam discovery evidence without changing anything.</summary>
[Command("re.product/steam.doctor", Summary = "Diagnose Steam discovery",
    PayloadType = "SteamDoctorView", Execution = CommandExecution.ReadOnly,
    Description =
        "Names the Steam root, every library, the client state, the remembered login and every "
        + "manifest the launcher could not read. It never starts Steam or writes to it.",
    Examples = new[] { "rl steam doctor" })]
public sealed class SteamDoctorCommand(ISteamOperations service)
    : ProductCommand<ISteamOperations, SteamDoctorInput>(service, "steam.doctor");

/// <summary>Input for the Steam doctor report.</summary>
public sealed record SteamDoctorInput();

/// <summary>Adds the generic Steam commands to a plugin.</summary>
public static class SteamCommandRegistration
{
    /// <summary>Registers list, status, Workshop inspection, install handoff, play and doctor.</summary>
    public static void AddSteamCommands(this IPluginBuilder builder)
    {
        builder.AddCommand<SteamListCommand, SteamListInput, ProductCommandResult>();
        builder.AddCommand<SteamStatusCommand, SteamStatusInput, ProductCommandResult>();
        builder.AddCommand<SteamWorkshopCommand, SteamWorkshopInput, ProductCommandResult>();
        builder.AddCommand<SteamInstallCommand, SteamInstallInput, ProductCommandResult>();
        builder.AddCommand<SteamPlayCommand, SteamPlayInput, ProductCommandResult>();
        builder.AddCommand<SteamDoctorCommand, SteamDoctorInput, ProductCommandResult>();
    }
}

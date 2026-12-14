using Re.Steam;

namespace Re.Module.Proton;

/// <summary>Plans and applies Steam's compatibility-tool mapping. The shared Steam writer owns the
/// file format and atomic write; this service owns tool resolution, the Steam-closed guard and the
/// post-write verification.</summary>
internal sealed class ProtonMappingService(
    Func<SteamEnvironment?> steamProvider,
    ProtonDiscovery discovery)
{
    private SteamEnvironment? ResolveSteam() => steamProvider();

    public ProtonMappingResult Preview(
        uint appId,
        string? tool,
        bool global)
    {
        var (selected, mapping) = Plan(appId, tool, global);
        var previous = Previous(appId, global);
        return new ProtonMappingResult(
            mapping.AppId,
            global,
            selected?.Name,
            previous,
            mapping.Changed,
            mapping.Path,
            null,
            Preview: true,
            previous is null
                ? "No compatibility tool is currently mapped."
                : $"Currently mapped: {previous}.");
    }

    public ProtonMappingResult Apply(
        uint appId,
        string? tool,
        bool global)
    {
        var steam = ResolveSteam();
        if (steam is null)
            throw new InvalidOperationException("Steam was not found; its config.vdf cannot be edited.");
        if (steam.ClientState.Running)
        {
            throw new InvalidOperationException(
                "Steam is running. Close Steam before changing compatibility mappings; "
                + "it rewrites config.vdf on exit.");
        }

        var (selected, mapping) = Plan(appId, tool, global);
        var previous = Previous(appId, global);
        if (!mapping.Changed)
        {
            return new ProtonMappingResult(
                mapping.AppId, global, selected?.Name, previous, false, mapping.Path, null,
                Preview: false, "The mapping already matches; nothing was written.");
        }

        var applied = SteamCompatibilityMapping.Apply(
            steam.Root, appId, selected?.MappingName, global);
        var after = SteamLaunchConfigurationProbe.Inspect(
            steam.Root, appId, steam.Libraries);
        if (selected is not null
            && !string.Equals(after.CompatTool, selected.MappingName, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "Steam's config.vdf was written but did not read back the requested mapping. "
                + "Restore " + (applied.BackupPath ?? "the config.vdf backup") + ".");
        }
        if (selected is null && after.CompatTool is not null && !after.CompatToolIsGlobal)
        {
            throw new InvalidOperationException(
                "Steam's config.vdf was written but still reports a per-app mapping. "
                + "Restore " + (applied.BackupPath ?? "the config.vdf backup") + ".");
        }

        return new ProtonMappingResult(
            applied.AppId,
            global,
            selected?.Name,
            previous,
            true,
            applied.Path,
            applied.BackupPath,
            Preview: false,
            selected is null
                ? "Removed the per-app mapping; Steam will use its default."
                : $"Mapped {selected.Name}; Steam will use it on the next launch.");
    }

    private (ProtonToolView? Selected, SteamCompatibilityChange Mapping) Plan(
        uint appId,
        string? tool,
        bool global)
    {
        var steam = ResolveSteam();
        if (steam is null)
            throw new InvalidOperationException("Steam was not found; no compatibility tool can be mapped.");
        if (!global && (appId == 0 || steam.FindApp(appId) is null))
        {
            throw new InvalidOperationException(
                $"Steam app {appId} has no manifest on this machine.");
        }

        ProtonToolView? selected = null;
        if (!string.IsNullOrWhiteSpace(tool))
        {
            selected = discovery.Find(tool)
                ?? throw new InvalidOperationException(
                    $"No installed Proton tool matches '{tool}'. Run 'rl proton list'.");
        }

        return (
            selected,
            SteamCompatibilityMapping.Preview(
                steam.Root, appId, selected?.MappingName, global));
    }

    private string? Previous(uint appId, bool global)
    {
        var steam = ResolveSteam();
        if (steam is null)
            return null;
        var value = SteamLaunchConfigurationProbe.Inspect(
            steam.Root, appId, steam.Libraries);
        return global || !value.CompatToolIsGlobal ? value.CompatTool : null;
    }
}

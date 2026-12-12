using Re.Application.Doctor;
using Re.Steam;

namespace Re.Module.Proton;

/// <summary>Read-only Proton diagnostics. It checks Steam discovery, tool visibility, managed
/// records and mapped tools without starting Steam or downloading anything.</summary>
internal sealed class ProtonDoctorProbe(
    SteamEnvironment? steam,
    ProtonDiscovery discovery,
    ProtonCatalog catalog,
    ProtonStateStore state) : IDoctorProbe
{
    internal const string SteamMissing = "proton.steam-missing";
    internal const string ToolsRootMissing = "proton.tools-root-missing";
    internal const string NoTools = "proton.no-tools";
    internal const string ManagedMissing = "proton.managed-missing";
    internal const string UpdateAvailable = "proton.update-available";
    internal const string MappedToolMissing = "proton.mapped-tool-missing";

    /// <inheritdoc />
    public string Id => "proton.local";

    /// <inheritdoc />
    public DoctorArea Area => DoctorArea.Ecosystem;

    /// <inheritdoc />
    public Task<IReadOnlyList<DoctorFinding>> InspectAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var findings = new List<DoctorFinding>();
        if (steam is null)
        {
            findings.Add(new DoctorFinding(
                SteamMissing, DoctorSeverity.Warning, "install-steam"));
            return Task.FromResult<IReadOnlyList<DoctorFinding>>(findings);
        }
        if (string.IsNullOrWhiteSpace(discovery.ToolsRoot)
            || !Directory.Exists(discovery.ToolsRoot))
        {
            findings.Add(new DoctorFinding(
                ToolsRootMissing, DoctorSeverity.Information, "launch-steam"));
        }

        var tools = discovery.List();
        if (tools.Count == 0)
        {
            findings.Add(new DoctorFinding(
                NoTools, DoctorSeverity.Warning, "install-proton"));
        }

        var managed = state.Read().Tools;
        foreach (var tool in managed.Where(tool => !Directory.Exists(tool.Path)))
        {
            findings.Add(new DoctorFinding(
                ManagedMissing, DoctorSeverity.Warning, "reinstall-proton")
            {
                Message = $"Managed record '{tool.Id}' points at a missing directory.",
                Details = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["id"] = tool.Id,
                },
            });
        }

        foreach (var tool in managed.Where(catalog.UpdateAvailable))
        {
            findings.Add(new DoctorFinding(
                UpdateAvailable, DoctorSeverity.Information, "update-proton")
            {
                Message = $"A newer pinned build is available for '{tool.Id}'.",
                Details = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["id"] = tool.Id,
                },
            });
        }

        foreach (var game in discovery.Games().Games.Where(game => game.ToolInstalled == false))
        {
            findings.Add(new DoctorFinding(
                MappedToolMissing, DoctorSeverity.Warning, "remap-proton")
            {
                Message = $"{game.Name} is mapped to '{game.CompatTool}', which is not installed.",
                Details = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["appId"] = game.AppId.ToString(
                        System.Globalization.CultureInfo.InvariantCulture),
                    ["tool"] = game.CompatTool ?? string.Empty,
                },
            });
        }

        return Task.FromResult<IReadOnlyList<DoctorFinding>>(findings);
    }
}

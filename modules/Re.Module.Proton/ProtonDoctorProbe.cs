using Re.Application.Doctor;
using Re.Steam;

namespace Re.Module.Proton;

/// <summary>Read-only Proton diagnostics. It checks Steam discovery, tool visibility, managed
/// records and mapped tools without starting Steam or downloading anything.</summary>
internal sealed class ProtonDoctorProbe : IDoctorProbe
{
    private readonly Func<SteamEnvironment?> _steam;
    private readonly ProtonDiscovery _discovery;
    private readonly Func<ProtonCatalog> _catalog;
    private readonly ProtonStateStore _state;

    public ProtonDoctorProbe(
        SteamEnvironment? steam,
        ProtonDiscovery discovery,
        ProtonCatalog catalog,
        ProtonStateStore state)
        : this(() => steam, discovery, () => catalog, state)
    {
    }

    public ProtonDoctorProbe(
        Func<SteamEnvironment?> steam,
        ProtonDiscovery discovery,
        Func<ProtonCatalog> catalog,
        ProtonStateStore state)
    {
        ArgumentNullException.ThrowIfNull(steam);
        ArgumentNullException.ThrowIfNull(discovery);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(state);
        _steam = steam;
        _discovery = discovery;
        _catalog = catalog;
        _state = state;
    }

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
        var steam = _steam();
        if (steam is null)
        {
            findings.Add(new DoctorFinding(
                SteamMissing, DoctorSeverity.Warning, "install-steam"));
            return Task.FromResult<IReadOnlyList<DoctorFinding>>(findings);
        }
        if (string.IsNullOrWhiteSpace(_discovery.ToolsRoot)
            || !Directory.Exists(_discovery.ToolsRoot))
        {
            findings.Add(new DoctorFinding(
                ToolsRootMissing, DoctorSeverity.Information, "launch-steam"));
        }

        var tools = _discovery.List();
        if (tools.Count == 0)
        {
            findings.Add(new DoctorFinding(
                NoTools, DoctorSeverity.Warning, "install-proton"));
        }

        var managed = _state.Read().Tools;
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

        ProtonCatalog? catalog = null;
        foreach (var tool in managed)
        {
            if (!(catalog ??= _catalog()).UpdateAvailable(tool))
                continue;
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

        foreach (var game in _discovery.Games().Games.Where(game => game.ToolInstalled == false))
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

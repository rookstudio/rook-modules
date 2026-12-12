using Re.Application.Doctor;
using Re.Steam;

namespace Re.Module.Steam;

/// <summary>Read-only Steam diagnostics. The probe never starts Steam or edits its files; it only
/// names local evidence and the action that repairs it.</summary>
internal sealed class SteamDoctorProbe(SteamCatalog catalog) : IDoctorProbe
{
    /// <inheritdoc />
    public string Id => "steam.local";

    /// <inheritdoc />
    public DoctorArea Area => DoctorArea.Ecosystem;

    /// <inheritdoc />
    public Task<IReadOnlyList<DoctorFinding>> InspectAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!catalog.SteamFound)
        {
            return Task.FromResult<IReadOnlyList<DoctorFinding>>(
            [
                new DoctorFinding("steam.missing", DoctorSeverity.Error, "install-steam"),
            ]);
        }

        var findings = new List<DoctorFinding>();
        foreach (var _ in catalog.ManifestIssues)
        {
            findings.Add(new DoctorFinding(
                "steam.manifest-unreadable", DoctorSeverity.Warning, "repair-steam-manifest"));
        }

        foreach (var app in catalog.AllApps.Where(
            app => app.InstallState == SteamInstallState.FilesCorrupt))
        {
            findings.Add(new DoctorFinding(
                "steam.files-corrupt", DoctorSeverity.Warning, "verify-steam-files"));
        }

        foreach (var app in catalog.Games)
        {
            var missing = catalog.WorkshopState(app.AppId).Items
                .Where(item => catalog.WorkshopItem(app.AppId, item.ItemId) is null)
                .ToArray();
            if (missing.Length > 0)
            {
                findings.Add(new DoctorFinding(
                    "steam.workshop-content-missing",
                    DoctorSeverity.Warning,
                    "verify-steam-files")
                {
                    Message = $"{missing.Length} recorded Workshop item(s) for "
                        + $"{app.Name} have no content directory.",
                    Details = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["appId"] = app.AppId.ToString(
                            System.Globalization.CultureInfo.InvariantCulture),
                        ["items"] = string.Join(",", missing.Select(item => item.ItemId)),
                    },
                });
            }

            var missingShared = app.SharedDepots
                .Where(depot => catalog.FindApp(depot.AppId) is null)
                .ToArray();
            if (missingShared.Length > 0)
            {
                findings.Add(new DoctorFinding(
                    "steam.shared-depot-owner-missing",
                    DoctorSeverity.Warning,
                    "verify-steam-files")
                {
                    Message = $"{app.Name} consumes {missingShared.Length} shared depot(s) whose "
                        + "owning app has no local manifest.",
                    Details = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["appId"] = app.AppId.ToString(
                            System.Globalization.CultureInfo.InvariantCulture),
                        ["owners"] = string.Join(
                            ",", missingShared.Select(depot => depot.AppId).Distinct()),
                    },
                });
            }
        }

        var missingTools = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var app in catalog.Games)
        {
            var launch = catalog.LaunchConfiguration(app.AppId);
            if (launch.CompatToolInstalled == false
                && !string.IsNullOrWhiteSpace(launch.CompatTool))
                missingTools.Add(launch.CompatTool);
        }

        foreach (var _ in missingTools)
        {
            findings.Add(new DoctorFinding(
                "steam.compat-tool-missing", DoctorSeverity.Warning, "install-compat-tool"));
        }

        return Task.FromResult<IReadOnlyList<DoctorFinding>>(findings);
    }
}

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

        foreach (var _ in catalog.Apps.Where(
            app => app.InstallState == SteamInstallState.FilesCorrupt))
        {
            findings.Add(new DoctorFinding(
                "steam.files-corrupt", DoctorSeverity.Warning, "verify-steam-files"));
        }

        return Task.FromResult<IReadOnlyList<DoctorFinding>>(findings);
    }
}

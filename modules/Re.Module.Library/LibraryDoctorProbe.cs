using Re.Application.Doctor;

namespace Re.Module.Library;

/// <summary>Read-only checks for local recipes. A missing path is a person's environment problem,
/// not a reason to hide the entry; the doctor names the exact recipe and what is missing.</summary>
internal sealed class LibraryDoctorProbe(LibraryRepository repository) : IDoctorProbe
{
    /// <inheritdoc />
    public string Id => "library.local";

    /// <inheritdoc />
    public DoctorArea Area => DoctorArea.Ecosystem;

    /// <inheritdoc />
    public async Task<IReadOnlyList<DoctorFinding>> InspectAsync(CancellationToken ct = default)
    {
        var findings = new List<DoctorFinding>();
        foreach (var game in await repository.ListAsync(ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            var profile = game.DefaultProfile;
            if (profile is null)
            {
                findings.Add(new DoctorFinding(
                    LocalGameErrors.ProfileInvalid, DoctorSeverity.Warning, "repair-local-recipe"));
                continue;
            }

            var readiness = LibraryRunner.Inspect(profile);
            if (!readiness.ExecutableFound)
            {
                findings.Add(new DoctorFinding(
                    "library.executable-missing", DoctorSeverity.Warning, "repair-local-recipe"));
            }
            if (!readiness.RunnerFound)
            {
                findings.Add(new DoctorFinding(
                    "library.runner-missing", DoctorSeverity.Warning, "repair-local-recipe"));
            }
            if (!readiness.WorkingDirectoryFound)
            {
                findings.Add(new DoctorFinding(
                    "library.workdir-missing", DoctorSeverity.Warning, "repair-local-recipe"));
            }
        }

        return findings;
    }
}

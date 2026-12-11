using Re.Application.Doctor;
using Re.Product;

namespace Re.Module.Library.Local;

/// <summary>Read-only checks for local recipe executables, runners and working directories. A
/// missing path is a person's environment problem, not a reason to hide the entry; prefix and
/// component checks belong to the optional <c>library.compat</c> module.</summary>
internal sealed class LibraryDoctorProbe(
    LibraryRecipeStore repository) : IDoctorProbe
{
    internal const string ExecutableMissing = "library.executable-missing";
    internal const string RunnerMissing = "library.runner-missing";
    internal const string WorkdirMissing = "library.workdir-missing";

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
                    ExecutableMissing, DoctorSeverity.Warning, "repair-local-recipe"));
            }
            if (!readiness.RunnerFound)
            {
                findings.Add(new DoctorFinding(
                    RunnerMissing, DoctorSeverity.Warning, "repair-local-recipe"));
            }
            if (!readiness.WorkingDirectoryFound)
            {
                findings.Add(new DoctorFinding(
                    WorkdirMissing, DoctorSeverity.Warning, "repair-local-recipe"));
            }
        }

        return findings;
    }
}

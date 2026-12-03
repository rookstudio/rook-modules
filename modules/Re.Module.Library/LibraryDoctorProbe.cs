using Re.Application.Doctor;
using Re.Module.Sdk;

namespace Re.Module.Library;

/// <summary>Read-only checks for local recipes, Wine/Proton prefixes, applied components and
/// optional tooling. A missing path is a person's environment problem, not a reason to hide the
/// entry; the doctor names the exact recipe and what is missing.</summary>
internal sealed class LibraryDoctorProbe(
    LibraryRepository repository,
    ModuleOptions? options = null) : IDoctorProbe
{
    internal const string ExecutableMissing = "library.executable-missing";
    internal const string RunnerMissing = "library.runner-missing";
    internal const string WorkdirMissing = "library.workdir-missing";
    internal const string PrefixMissing = "library.prefix-missing";
    internal const string PrefixUninitialized = "library.prefix-uninitialized";
    internal const string PrefixInvalid = "library.prefix-invalid";
    internal const string PrefixArchMismatch = "library.prefix-arch-mismatch";
    internal const string ComponentManifestInvalid = "library.component-manifest-invalid";
    internal const string ComponentFilesMissing = "library.component-files-missing";
    internal const string ComponentOverridesMissing = "library.component-overrides-missing";
    internal const string WinetricksMissing = "library.winetricks-missing";

    /// <inheritdoc />
    public string Id => "library.local";

    /// <inheritdoc />
    public DoctorArea Area => DoctorArea.Ecosystem;

    /// <inheritdoc />
    public async Task<IReadOnlyList<DoctorFinding>> InspectAsync(CancellationToken ct = default)
    {
        var findings = new List<DoctorFinding>();
        var hasWineProfile = false;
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

            var kind = LibraryRunner.Kind(profile);
            if (kind == LibraryRunnerKinds.Wine)
                hasWineProfile = true;
            if (kind is not (LibraryRunnerKinds.Wine or LibraryRunnerKinds.Proton)
                || string.IsNullOrWhiteSpace(profile.Prefix))
            {
                continue;
            }

            InspectPrefix(profile, findings);
        }

        if (hasWineProfile && PrefixTools.FindWinetricks(EffectiveOptions()) is null)
        {
            findings.Add(new DoctorFinding(
                WinetricksMissing, DoctorSeverity.Information, "install-winetricks"));
        }

        return findings;
    }

    private static void InspectPrefix(
        LocalLaunchProfile profile,
        ICollection<DoctorFinding> findings)
    {
        var prefix = profile.Prefix!;
        if (!Directory.Exists(prefix))
        {
            findings.Add(new DoctorFinding(
                PrefixMissing, DoctorSeverity.Warning, "init-library-prefix"));
            return;
        }

        if (!File.Exists(Path.Combine(prefix, "system.reg")))
        {
            findings.Add(new DoctorFinding(
                PrefixUninitialized, DoctorSeverity.Warning, "init-library-prefix"));
            return;
        }

        PrefixLayout layout;
        try
        {
            layout = PrefixComponents.ReadLayout(prefix);
        }
        catch (ComponentException)
        {
            findings.Add(new DoctorFinding(
                PrefixInvalid, DoctorSeverity.Warning, "init-library-prefix"));
            return;
        }

        if (!string.IsNullOrWhiteSpace(profile.WineArch)
            && !profile.WineArch.Equals(layout.Arch, StringComparison.Ordinal))
        {
            findings.Add(new DoctorFinding(
                PrefixArchMismatch, DoctorSeverity.Warning, "repair-local-recipe"));
        }

        IReadOnlyList<PrefixComponentRecord> records;
        try
        {
            records = PrefixComponents.Records(prefix);
        }
        catch (ComponentException)
        {
            findings.Add(new DoctorFinding(
                ComponentManifestInvalid, DoctorSeverity.Warning, "revert-prefix-component"));
            return;
        }

        if (records.Count == 0)
            return;

        if (PrefixComponents.MissingFiles(prefix).Count > 0)
        {
            findings.Add(new DoctorFinding(
                ComponentFilesMissing, DoctorSeverity.Warning, "reapply-prefix-component"));
        }

        var overrides = profile.DllOverridesOrEmpty;
        if (records.Any(record => record.AppliedOverrides.Any(pair =>
            !overrides.TryGetValue(pair.Key, out var value)
            || !value.Equals(pair.Value, StringComparison.Ordinal))))
        {
            findings.Add(new DoctorFinding(
                ComponentOverridesMissing, DoctorSeverity.Warning, "reapply-prefix-component"));
        }
    }

    private ModuleOptions EffectiveOptions() =>
        options ?? new ModuleOptions(
            false, null, new Dictionary<string, string>(StringComparer.Ordinal));
}

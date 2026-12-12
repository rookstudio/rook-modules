using Re.Application.Doctor;
using Re.Module.Sdk;
using Re.Product;

namespace Re.Module.Proton.Compatibility;

/// <summary>Read-only checks for Wine/Proton prefixes, applied components and optional
/// winetricks. It never creates a prefix or downloads a component.</summary>
internal sealed class CompatibilityDoctorProbe(
    ILibraryRecipeAuthority repository,
    ModuleOptions options) : IDoctorProbe
{
    internal const string PrefixMissing = "library.prefix-missing";
    internal const string PrefixUninitialized = "library.prefix-uninitialized";
    internal const string PrefixInvalid = "library.prefix-invalid";
    internal const string PrefixArchMismatch = "library.prefix-arch-mismatch";
    internal const string ComponentManifestInvalid = "library.component-manifest-invalid";
    internal const string ComponentFilesMissing = "library.component-files-missing";
    internal const string ComponentOverridesMissing = "library.component-overrides-missing";
    internal const string WinetricksMissing = "library.winetricks-missing";

    /// <inheritdoc />
    public string Id => "proton.compat";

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
                continue;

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

        if (hasWineProfile && PrefixTools.FindWinetricks(options) is null)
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
}

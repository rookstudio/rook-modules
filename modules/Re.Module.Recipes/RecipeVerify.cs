using Re.GameFamilies.Loaders;
using Re.GameKit;
using Re.Product;

namespace Re.Module.Recipes;

/// <summary>One pack's install integrity: the store install, the loader manifest and every file
/// the resolved profile records. Verification is read-only; repair restores the loader and only
/// the affected profile files, at the exact recorded versions, through the confined profile
/// writer.</summary>
internal static class RecipeVerify
{
    /// <summary>What <see cref="GameVerifyResult.Checked"/> counts: files.</summary>
    internal const string CheckedKind = "files";

    /// <summary>A config file a package owns was edited by the user; it is a warning, not damage.</summary>
    internal const string ConfigEdited = "recipe.profile-config-edited";

    /// <summary>A config file a package owns is absent; it is a warning, not damage.</summary>
    internal const string ConfigMissing = "recipe.profile-config-missing";

    /// <summary>A config file a package owns could not be read.</summary>
    internal const string ConfigUnreadable = "recipe.profile-config-unreadable";

    /// <summary>Checks one pack without writing or reaching the network.</summary>
    internal static Task<GameVerifyResult> VerifyAsync(
        RecipeRuntime runtime,
        GamePack pack,
        string? instanceId,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(pack);
        EnsureInstance(pack, instanceId);
        var inspection = Inspect(runtime, pack, instanceId, ct);
        return Task.FromResult(inspection.ToResult(repaired: 0));
    }

    /// <summary>Restores what verification found damaged. The loader is reinstalled from its exact
    /// pinned archive; profile files are re-downloaded from the exact recorded package version and
    /// only the affected paths are written.</summary>
    internal static async Task<GameVerifyResult> RepairAsync(
        RecipeRuntime runtime,
        GamePack pack,
        GameRepairRequest request,
        IProgress<GameUpdateProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(pack);
        ArgumentNullException.ThrowIfNull(request);
        EnsureInstance(pack, request.InstanceId);
        if (!request.Confirmed)
        {
            throw new GameUpdateException(
                GameUpdateErrorCodes.ConfirmationRequired,
                "Repairing a pack writes loader and profile files; re-run with confirmation.");
        }
        _ = progress;

        var before = Inspect(runtime, pack, request.InstanceId, ct);
        var warnings = new List<string>(before.Warnings);
        if (runtime.EffectfulRefusal(pack) is { } refusal)
        {
            warnings.Add($"Repair is unavailable: {refusal}");
        }
        else if (before.Status.Running)
        {
            warnings.Add($"{pack.DisplayName} is running; nothing was repaired.");
        }
        else
        {
            var loader = before.Status.Loader;
            var loaderDamaged = !loader.Installed
                || loader.MissingFiles.Count > 0
                || loader.TamperedFiles.Count > 0;
            if (loaderDamaged)
            {
                if (!request.AllowDownload)
                {
                    warnings.Add(
                        $"The {runtime.LoaderLabel(pack)} is missing or changed; re-run with "
                        + "--allow-download to reinstall it.");
                }
                else if (!before.Status.Installed)
                {
                    warnings.Add(
                        $"The game is not installed in {runtime.StoreName(pack)}, so the loader "
                        + "cannot be repaired.");
                }
                else
                {
                    var result = await runtime.InstallLoaderAsync(
                            pack,
                            force: true,
                            allowNetwork: true,
                            allowWrite: true,
                            ct)
                        .ConfigureAwait(false);
                    warnings.Add(result.Detail);
                    warnings.AddRange(result.Warnings);
                }
            }

            await RepairProfileAsync(runtime, pack, before, request.AllowDownload, warnings, ct)
                .ConfigureAwait(false);
        }

        var after = Inspect(runtime, pack, request.InstanceId, ct);
        var repaired = before.Findings.Count(finding => !after.Findings.Any(candidate =>
            string.Equals(candidate.Kind, finding.Kind, StringComparison.Ordinal)
            && string.Equals(candidate.Path, finding.Path, StringComparison.Ordinal)));
        return after.ToResult(repaired) with
        {
            Warnings = [.. warnings, .. after.Warnings],
        };
    }

    private static async Task RepairProfileAsync(
        RecipeRuntime runtime,
        GamePack pack,
        Inspection before,
        bool allowDownload,
        List<string> warnings,
        CancellationToken ct)
    {
        if (before.Issues.Count == 0)
            return;
        if (!allowDownload)
        {
            warnings.Add(
                "Profile files are missing or changed; re-run with --allow-download to restore "
                + "the exact package versions.");
            return;
        }
        var profileName = before.ProfileName;
        if (profileName is null)
            return;
        var family = runtime.LoaderFamily(pack)
            ?? throw new InvalidOperationException(
                $"Pack '{pack.Id}' names loader primitive '{pack.Loader.Primitive}', but no "
                + "loader-family provider is registered for it.");
        var client = runtime.CreateSource(pack);
        using var lease = client as IDisposable;
        var writes = new List<ProfileFileWrite>();
        foreach (var group in before.Issues.GroupBy(
                     issue => issue.PackageKey,
                     StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            var first = group.First();
            try
            {
                var version = await client.GetVersionAsync(
                        first.Namespace,
                        first.Name,
                        first.Version,
                        ct)
                    .ConfigureAwait(false);
                if (!string.Equals(version.Version, first.Version, StringComparison.Ordinal))
                {
                    warnings.Add(
                        $"Package {group.Key} resolved to {version.Version}, not the recorded "
                        + $"{first.Version}; its files were left in place.");
                    continue;
                }
                var download = await client.DownloadAsync(version, ct).ConfigureAwait(false);
                var mapped = await Task.Run(
                        () => family.Map(
                            download.Bytes,
                            first.Namespace,
                            first.Name,
                            pack.Profile.Variant,
                            warnings),
                        ct)
                    .ConfigureAwait(false);
                var expected = mapped.ToDictionary(
                    file => file.Path,
                    file => file.Content,
                    StringComparer.Ordinal);
                foreach (var affected in group)
                {
                    if (!expected.TryGetValue(affected.Path, out var content))
                    {
                        warnings.Add(
                            $"Package {group.Key} {first.Version} no longer contains "
                            + $"'{affected.Path}'; the existing file was left in place.");
                        continue;
                    }
                    writes.Add(new ProfileFileWrite(
                        $"profiles/{profileName}/{affected.Path}",
                        content));
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                warnings.Add($"Package {group.Key} could not be restored: {exception.Message}");
            }
        }
        if (writes.Count == 0)
            return;
        try
        {
            await before.Context.Profiles.ApplyAsync(
                    new ProfileChange(profileName, writes, []),
                    ct)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException
            or InvalidOperationException
            or PathSafetyException)
        {
            warnings.Add($"The profile could not be repaired: {exception.Message}");
        }
    }

    private static Inspection Inspect(
        RecipeRuntime runtime,
        GamePack pack,
        string? instanceId,
        CancellationToken ct)
    {
        var context = runtime.InspectContext(pack, ct);
        if (!RecipeContent.TryResolveInstance(
                pack,
                context.Profiles,
                instanceId,
                requireExistingProfile: true,
                out var target,
                out var resolveError))
        {
            throw new GameUpdateException(
                GameUpdateErrorCodes.NoInstance,
                resolveError);
        }
        var status = context.Status;
        var findings = new List<GameVerifyFinding>();
        var warnings = new List<string>();
        var issues = new List<ProfileFileIssue>();
        var checkedCount = 0;
        var missingCount = 0;

        if (!status.Installed)
        {
            findings.Add(new GameVerifyFinding(
                "missing",
                $"{pack.DisplayName} is not installed in {runtime.StoreName(pack)}."));
            missingCount++;
        }

        var loader = status.Loader;
        var label = runtime.LoaderLabel(pack);
        if (!loader.Installed)
        {
            findings.Add(new GameVerifyFinding(
                "missing",
                $"The {label} is not installed. {loader.Detail}",
                null));
            missingCount++;
        }
        else
        {
            checkedCount += loader.FileCount;
            foreach (var path in loader.MissingFiles)
            {
                missingCount++;
                findings.Add(new GameVerifyFinding(
                    "missing",
                    $"The {label} file '{path}' is missing.",
                    path));
            }
            foreach (var path in loader.TamperedFiles)
            {
                findings.Add(new GameVerifyFinding(
                    "mismatch",
                    $"The {label} file '{path}' changed after installation.",
                    path));
            }
            foreach (var path in loader.ExtraFiles)
            {
                warnings.Add(
                    $"'{path}' is under the {label} directories but is not recorded by this "
                    + "launcher; it is left untouched.");
            }
        }

        if (target.ProfileName is null)
        {
            warnings.Add($"No profile is active; only the {label} was verified.");
        }
        else
        {
            InspectProfile(
                context,
                target.ProfileName!,
                runtime.ConfigRoots(pack),
                findings,
                issues,
                warnings,
                ref checkedCount,
                ref missingCount);
        }

        return new Inspection(
            context,
            status,
            findings,
            warnings,
            issues,
            checkedCount,
            missingCount,
            target.InstanceId,
            target.ProfileName!,
            runtime.LoaderLabel(pack));
    }

    private static void InspectProfile(
        RecipeContext context,
        string profileName,
        IReadOnlyList<string> configRoots,
        List<GameVerifyFinding> findings,
        List<ProfileFileIssue> issues,
        List<string> warnings,
        ref int checkedCount,
        ref int missingCount)
    {
        ProfileDocument document;
        try
        {
            document = context.Profiles.Read(profileName);
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException
            or InvalidDataException)
        {
            warnings.Add($"Profile '{profileName}' could not be read: {exception.Message}");
            return;
        }
        var root = context.Layout.ProfileRoot(profileName);
        foreach (var package in document.Packages)
        {
            foreach (var file in package.Files)
            {
                checkedCount++;
                var isConfig = IsConfig(file.Path, configRoots);
                string path;
                try
                {
                    path = PathSafety.CombineWithin(root, file.Path);
                }
                catch (Exception exception) when (exception is PathSafetyException
                    or ArgumentException)
                {
                    findings.Add(new GameVerifyFinding(
                        "unreadable",
                        $"Package {package.Key} records an unsafe path '{file.Path}'.",
                        file.Path));
                    issues.Add(Issue(package, file.Path, "unreadable"));
                    continue;
                }
                try
                {
                    if (!File.Exists(path))
                    {
                        if (isConfig)
                        {
                            warnings.Add(
                                $"{ConfigMissing}: package {package.Key} owns the missing "
                                + $"config '{file.Path}'.");
                            findings.Add(new GameVerifyFinding(
                                ConfigMissing,
                                $"Package {package.Key} {package.Version} owns the missing "
                                + $"config '{file.Path}'.",
                                path));
                            continue;
                        }
                        missingCount++;
                        findings.Add(new GameVerifyFinding(
                            "missing",
                            $"Package {package.Key} {package.Version} is missing "
                            + $"'{file.Path}'.",
                            path));
                        issues.Add(Issue(package, file.Path, "missing"));
                        continue;
                    }
                    var digest = AtomicFile.Sha256File(path);
                    if (!string.Equals(digest, file.Sha256, StringComparison.Ordinal))
                    {
                        if (isConfig)
                        {
                            warnings.Add(
                                $"{ConfigEdited}: package {package.Key} config "
                                + $"'{file.Path}' was edited by the user and is left as is.");
                            findings.Add(new GameVerifyFinding(
                                ConfigEdited,
                                $"Package {package.Key} owns '{file.Path}', which was edited "
                                + "after installation; user configuration is never repaired.",
                                path));
                            continue;
                        }
                        findings.Add(new GameVerifyFinding(
                            "mismatch",
                            $"Package {package.Key} owns '{file.Path}', which no longer matches "
                            + "its recorded SHA-256.",
                            path));
                        issues.Add(Issue(package, file.Path, "mismatch"));
                    }
                }
                catch (Exception exception) when (exception is IOException
                    or UnauthorizedAccessException)
                {
                    if (isConfig)
                    {
                        warnings.Add(
                            $"{ConfigUnreadable}: package {package.Key} config '{file.Path}' "
                            + $"could not be read: {exception.Message}");
                        findings.Add(new GameVerifyFinding(
                            ConfigUnreadable,
                            $"Package {package.Key} config '{file.Path}' could not be read.",
                            path));
                        continue;
                    }
                    findings.Add(new GameVerifyFinding(
                        "unreadable",
                        $"Package {package.Key} file '{file.Path}' could not be read: "
                        + exception.Message,
                        path));
                    issues.Add(Issue(package, file.Path, "unreadable"));
                }
            }
        }
    }

    private static bool IsConfig(string path, IReadOnlyList<string> configRoots) =>
        configRoots.Any(root => path.StartsWith(root + "/", StringComparison.Ordinal));

    private static bool IsConfigFinding(GameVerifyFinding finding) =>
        finding.Kind is ConfigEdited or ConfigMissing or ConfigUnreadable;

    private static ProfileFileIssue Issue(InstalledPackage package, string path, string kind) =>
        new(package.Key, package.Namespace, package.Name, package.Version, path, kind);

    private static void EnsureInstance(GamePack pack, string? instanceId)
    {
        if (RecipeContent.TryParseInstanceTarget(
                pack,
                instanceId,
                out _,
                out _,
                out var error))
        {
            return;
        }
        throw new GameUpdateException(
            GameUpdateErrorCodes.NoInstance,
            error);
    }

    private sealed record ProfileFileIssue(
        string PackageKey,
        string Namespace,
        string Name,
        string Version,
        string Path,
        string Kind);

    private sealed class Inspection(
        RecipeContext context,
        RecipePackStatus status,
        IReadOnlyList<GameVerifyFinding> findings,
        IReadOnlyList<string> warnings,
        IReadOnlyList<ProfileFileIssue> issues,
        int checkedCount,
        int missingCount,
        string instanceId,
        string? profileName,
        string loaderLabel)
    {
        public RecipeContext Context { get; } = context;

        public RecipePackStatus Status { get; } = status;

        public IReadOnlyList<GameVerifyFinding> Findings { get; } = findings;

        public IReadOnlyList<string> Warnings { get; } = warnings;

        public IReadOnlyList<ProfileFileIssue> Issues { get; } = issues;

        public string? ProfileName { get; } = profileName;

        public GameVerifyResult ToResult(int repaired)
        {
            var label = loaderLabel;
            var damaged = Findings.Count(finding => !IsConfigFinding(finding));
            var configWarnings = Findings.Count(IsConfigFinding);
            var summary = damaged == 0
                ? configWarnings == 0
                    ? "Every checked loader and profile file is present and correct."
                    : "Every installable loader and profile file is present and correct; "
                        + $"{configWarnings} user config file(s) differ and are left untouched."
                : $"{damaged} install finding(s) remain for the {label} and the active profile.";
            return new GameVerifyResult(
                Status.Pack.EcosystemId,
                instanceId,
                damaged == 0,
                checkedCount,
                missingCount,
                repaired,
                summary)
            {
                Findings = Findings,
                Warnings = Warnings,
                ChecksKind = CheckedKind,
            };
        }
    }
}

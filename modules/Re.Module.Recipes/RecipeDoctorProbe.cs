using Re.Application.Doctor;

namespace Re.Module.Recipes;

/// <summary>Read-only health of the recipes pack catalog. The probe reports catalog-level facts
/// only; it never walks pack directories or inspects a game install, so a doctor run stays cheap
/// with hundreds of packs.</summary>
internal sealed class RecipeDoctorProbe(RecipeRuntime runtime) : IDoctorProbe
{
    /// <inheritdoc />
    public string Id => "recipes.packs";

    /// <inheritdoc />
    public DoctorArea Area => DoctorArea.Ecosystem;

    /// <inheritdoc />
    public Task<IReadOnlyList<DoctorFinding>> InspectAsync(CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ct.ThrowIfCancellationRequested();
        var findings = new List<DoctorFinding>();
        var catalog = runtime.Catalog;
        var (feed, feedError) = PackFeedLayout.ReadState(runtime.Paths.Data);
        if (feedError is not null)
        {
            findings.Add(new DoctorFinding(
                "recipes.feed-state",
                DoctorSeverity.Warning,
                "repair-recipes-packs")
            {
                Message = feedError,
            });
        }
        else if (feed?.Active is { } active
                 && !PackFeedLayout.TryGeneration(runtime.Paths.Data, active, out _))
        {
            findings.Add(new DoctorFinding(
                "recipes.feed-active-missing",
                DoctorSeverity.Warning,
                "repair-recipes-packs")
            {
                Message = $"The active pack feed generation '{active}' is missing; the embedded "
                    + "packs remain in use until the feed is repaired or rolled back.",
            });
        }

        foreach (var error in runtime.Vocabulary.ProviderErrors())
        {
            findings.Add(new DoctorFinding(
                "recipes.providers-missing",
                DoctorSeverity.Error,
                "repair-recipes-packs")
            {
                Message = error,
            });
        }

        foreach (var conflict in runtime.Vocabulary.Families.Conflicts)
        {
            findings.Add(new DoctorFinding(
                "recipes.loader-provider-conflict",
                DoctorSeverity.Warning,
                "repair-recipes-packs")
            {
                Message = $"Loader family '{conflict.Key}' was claimed by "
                    + $"'{conflict.IncomingOwner ?? "an unknown owner"}' after "
                    + $"'{conflict.ExistingOwner ?? "the host"}'.",
            });
        }

        foreach (var conflict in runtime.Vocabulary.Sources.Conflicts)
        {
            findings.Add(new DoctorFinding(
                "recipes.source-provider-conflict",
                DoctorSeverity.Warning,
                "repair-recipes-packs")
            {
                Message = $"Package source '{conflict.Key}' was claimed by "
                    + $"'{conflict.IncomingOwner ?? "an unknown owner"}' after "
                    + $"'{conflict.ExistingOwner ?? "the host"}'.",
            });
        }

        if (catalog.Errors.Count > 0)
        {
            findings.Add(new DoctorFinding(
                "recipes.catalog-errors",
                DoctorSeverity.Error,
                "repair-recipes-packs")
            {
                Message = catalog.Errors.Count == 1
                    ? catalog.Errors[0]
                    : $"{catalog.Errors.Count} pack catalog errors: {catalog.Errors[0]}",
                Details = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["errors"] = catalog.Errors.Count.ToString(
                        System.Globalization.CultureInfo.InvariantCulture),
                },
            });
        }

        if (!catalog.IsTrusted)
        {
            findings.Add(new DoctorFinding(
                "recipes.index-untrusted",
                DoctorSeverity.Error,
                "repair-recipes-packs")
            {
                Message = "The combined pack catalog is not fully trusted (an embedded or "
                    + "external index failed); effectful recipes are disabled until the module "
                    + "or feed is repaired.",
            });
        }

        var untrusted = catalog.Packs.Count(pack => !pack.Trusted);
        if (untrusted > 0)
        {
            findings.Add(new DoctorFinding(
                "recipes.pack-untrusted",
                DoctorSeverity.Warning,
                "repair-recipes-packs")
            {
                Message = $"{untrusted} pack(s) are not admitted by a signed pack index.",
                Details = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["packs"] = untrusted.ToString(
                        System.Globalization.CultureInfo.InvariantCulture),
                },
            });
        }

        if (catalog.Packs.Count == 0)
        {
            findings.Add(new DoctorFinding(
                "recipes.packs-empty",
                DoctorSeverity.Error,
                "repair-recipes-packs")
            {
                Message = "The recipes module contributed no game packs.",
            });
        }

        if (!runtime.AllowEffects)
        {
            findings.Add(new DoctorFinding(
                "recipes.effects-disabled",
                DoctorSeverity.Warning,
                "enable-recipes-effects")
            {
                Message = runtime.Catalog.IsTrusted
                    ? "Effectful recipes are disabled by RL_RECIPE_EFFECTS=0; pack cards remain "
                        + "read-only."
                    : "Effectful recipes are disabled because the signed pack index is not "
                        + "trusted.",
            });
        }

        return Task.FromResult<IReadOnlyList<DoctorFinding>>(findings);
    }
}

using Re.Product;

namespace Re.GameFamilies.Loaders;

/// <summary>Everything a loader-family install rule may use to choose files. The context carries
/// no pack identity: a rule sees the package source's namespace/name/version and the family's
/// profile variant. Choices are the caller's explicit headless answers to the proposal.</summary>
public sealed record LoaderInstallRequest(
    string Namespace,
    string Name,
    string Version,
    string Variant,
    IReadOnlyDictionary<string, string> Choices)
{
    /// <summary>Optional read-only installed-file inventory for rules that evaluate file
    /// dependencies. Null means the caller supplied no inventory and such dependencies stay
    /// explicitly unresolved.</summary>
    public IInstalledFileInventory? Inventory { get; init; }
}

/// <summary>One value a provider offers for an install choice group.</summary>
public sealed record InstallChoiceOption(string Id, string Label);

/// <summary>One group a package needs before its file plan is complete. A group is either a
/// single value or a comma-separated multi-selection; the caller answers it by group id.</summary>
public sealed record InstallChoiceGroup(
    string Id,
    string Label,
    IReadOnlyList<InstallChoiceOption> Options,
    bool Multiple = false);

/// <summary>A provider's complete file proposal for one package archive. A plan with choices and
/// no files is a request for explicit headless answers; a plan with files and choices is
/// malformed. <see cref="ModType"/> is stable provider metadata, not a path.</summary>
public sealed record LoaderInstallPlan(
    string RuleId,
    string ModType,
    IReadOnlyList<PackageFile> Files,
    IReadOnlyList<InstallChoiceGroup> Choices,
    IReadOnlyList<string> Warnings)
{
    /// <summary>Whether the caller must answer <see cref="Choices"/> before applying.</summary>
    public bool NeedsChoice => Files.Count == 0 && Choices.Count > 0;

    /// <summary>The provider's hash of the exact answers and sources that produced
    /// <see cref="Files"/>. Empty when a rule does not compute one. Recipes records it with the
    /// installed package so a later replay can detect drift.</summary>
    public string PlanHash { get; init; } = string.Empty;

    /// <summary>The installer dialect that produced the plan, such as <c>fomod</c> or
    /// <c>manual</c>. Empty when the rule does not name one; it is metadata, not a path.</summary>
    public string Installer { get; init; } = string.Empty;
}

/// <summary>One compiled install rule. Rules are ordered by <see cref="Priority"/> descending,
/// then declaration order. A rule returns null when the archive is not its dialect; returning a
/// proposal wins the chain, so a provider never falls through after claiming a package.</summary>
public sealed record LoaderInstallRule(
    string Id,
    string ModType,
    int Priority,
    Func<byte[], LoaderInstallRequest, ICollection<string>, LoaderInstallPlan?> TryPlan);

/// <summary>The stable refusal a loader-family install chain raises when a package needs choices
/// or a provider returns a malformed plan. The family still owns the exact alternatives.</summary>
public sealed class LoaderInstallPlanException(string code, string message) : Exception(message)
{
    /// <summary>Stable code for a surface to key on.</summary>
    public string Code { get; } = code;

    /// <summary>A choice group with no explicit answer.</summary>
    public const string ChoiceRequired = "loader.choice-required";

    /// <summary>A provider returned a plan that cannot be applied as written.</summary>
    public const string InvalidPlan = "loader.invalid-plan";
}

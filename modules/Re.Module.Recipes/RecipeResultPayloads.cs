using Re.Product;
using Re.Vocab.Core;

namespace Re.Module.Recipes;

/// <summary>Thin contract-4 adapter for recipe command results. The host's module boundary
/// currently accepts only <see cref="ProductCommandResult"/>; this base keeps the fields the
/// legacy presenter draws, the typed <see cref="ProductCommandResult.Payload"/> the machine
/// surface reads, and a structured <see cref="ProductCommandResult.Error"/> in one place.</summary>
internal abstract record RecipeCommandResult : ProductCommandResult
{
    protected RecipeCommandResult(
        bool succeeded,
        IReadOnlyList<ResultField> fields,
        object payload,
        ProductError? error = null)
        : base(succeeded, fields, payload)
    {
        Error = error;
    }

    protected static ProductError FailureError(string? code, string message, string? next = null) =>
        new(string.IsNullOrWhiteSpace(code) ? "recipe.failed" : code, message, next);
}

internal sealed record RecipeFeedGenerationPayload(
    IReadOnlyList<RecipeFeedGeneration> Generations);

internal sealed record RecipeCatalogPayload(
    IReadOnlyList<RecipeCatalogRow> Games,
    IReadOnlyList<string> Errors);

internal sealed record RecipeStatusPayload(
    RecipeStatusRow Status,
    string Next,
    string LayoutRoot,
    string? StoreRoot,
    string? BuildId);

internal sealed record RecipeActionPayload(
    bool Succeeded,
    bool Refused,
    string Detail,
    string? Version,
    IReadOnlyList<string> Warnings,
    string? Code);

internal sealed record RecipeSearchPayload(IReadOnlyList<RecipeSearchRow> Packages);

internal sealed record RecipeOutdatedPayload(IReadOnlyList<RecipeOutdatedRow> Packages);

internal sealed record RecipeLoaderVerifyPayload(
    string Id,
    bool Installed,
    bool Healthy,
    string? Version,
    string Integrity,
    int FileCount,
    IReadOnlyList<string> MissingFiles,
    IReadOnlyList<string> TamperedFiles,
    IReadOnlyList<string> ExtraFiles,
    string Next,
    string? Code,
    IReadOnlyList<string> Warnings);

internal sealed record RecipeOrderPayload(
    string Pack,
    string? Profile,
    IReadOnlyList<RecipeOrderRow> Order);

internal sealed record RecipePlanPayload(
    string Pack,
    IReadOnlyList<RecipePlanPackage> Packages,
    IReadOnlyList<string> Warnings)
{
    public bool NeedsChoice => Packages.Any(package => package.NeedsChoice);
}

internal sealed record RecipePlayPayload(
    bool Started,
    string Mode,
    string Command,
    string? Error,
    string Next,
    string? Warning);

internal sealed record RecipeResultPayload(
    bool Succeeded,
    string Error,
    IReadOnlyList<string> Warnings,
    string? Code = null,
    string? Next = null);

internal sealed record RecipeProfileArchivePayload(
    bool Succeeded,
    string Action,
    string Profile,
    int Packages,
    int Files,
    string? Path);

internal sealed record RecipePackageResultPayload(
    bool Succeeded,
    string? Code,
    string Detail,
    IReadOnlyList<string> Packages,
    IReadOnlyList<string> Warnings);

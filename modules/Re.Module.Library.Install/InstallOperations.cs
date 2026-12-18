using System.Globalization;
using Re.Abi;
using Re.Application;
using Re.Application.Operations;
using Re.Module.Sdk;
using Re.Product;
using Re.Vocab.Core;

namespace Re.Module.Library.Install;

/// <summary>The installer surface exposed to the CLI.</summary>
public interface IInstallOperations : IProductOperations;

/// <summary>Plans and runs typed local installer recipes. Every effect is a validated step and
/// the engine never uses a shell.</summary>
internal sealed class InstallOperations(
    ILibraryRecipeAuthority games,
    LibraryInstallRepository installs,
    ModuleOptions options) : IInstallOperations
{
    private readonly LibraryInstaller _installer = new(games, installs, options);

    public async Task<ProductCommandResult> ExecuteAsync(
        string operation,
        object input,
        IExecutionContext context,
        CancellationToken ct)
    {
        try
        {
            return (operation, input) switch
            {
                ("library.install.plan", LibraryInstallPlanInput value) =>
                    await InstallPlanAsync(value, ct).ConfigureAwait(false),
                ("library.install.run", LibraryInstallRunInput value) =>
                    await InstallRunAsync(value, ct).ConfigureAwait(false),
                ("library.install.status", LibraryInstallStatusInput value) =>
                    await InstallStatusAsync(value, ct).ConfigureAwait(false),
                ("library.install.repair", LibraryInstallRepairInput value) =>
                    await InstallRepairAsync(value, ct).ConfigureAwait(false),
                ("library.install.uninstall", LibraryInstallUninstallInput value) =>
                    await InstallUninstallAsync(value, ct).ConfigureAwait(false),
                ("library.install.verify", LibraryInstallVerifyInput value) =>
                    await InstallVerifyAsync(value, ct).ConfigureAwait(false),
                _ => ProductCommandResult.Failure(
                    $"Installer operation '{operation}' is not available in this build."),
            };
        }
        catch (InstallerException exception)
        {
            return ProductCommandResult.Refusal(exception.Code, exception.Message);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return ProductCommandResult.Failure(exception.Message);
        }
    }
    private async Task<ProductCommandResult> InstallPlanAsync(
        LibraryInstallPlanInput input,
        CancellationToken ct)
    {
        var loaded = LibraryInstallerRecipe.Load(input.Recipe);
        var root = _installer.ResolveRoot(loaded, input.InstallDir);
        var plan = await _installer.PlanAsync(loaded, root, ct).ConfigureAwait(false);
        return InstallPlanResult(plan);
    }

    private async Task<ProductCommandResult> InstallRunAsync(
        LibraryInstallRunInput input,
        CancellationToken ct)
    {
        var loaded = LibraryInstallerRecipe.Load(input.Recipe);
        var root = _installer.ResolveRoot(loaded, input.InstallDir);
        var plan = await _installer.PlanAsync(loaded, root, ct).ConfigureAwait(false);
        if (!input.Yes)
            return InstallPreview(plan, "install");

        var result = await _installer.RunAsync(loaded, root, ct).ConfigureAwait(false);
        return InstallResult(result);
    }

    private async Task<ProductCommandResult> InstallStatusAsync(
        LibraryInstallStatusInput input,
        CancellationToken ct)
    {
        var state = await _installer.StateAsync(input.Id.Trim(), ct).ConfigureAwait(false);
        if (state is null)
        {
            return ProductCommandResult.Refusal(
                InstallerErrors.NotInstalled,
                $"No installer record for '{input.Id}'. Run 'rl library install plan RECIPE'.");
        }

        var fields = new List<ResultField>
        {
            new("Action", "install.status"),
            new("Recipe", state.RecipeId),
            new("Name", state.Name),
            new("Status", state.Status),
            new("Install root", state.InstallRoot),
            new("Stage", state.StageIndex.ToString(CultureInfo.InvariantCulture)),
            new("Step", state.StepIndex.ToString(CultureInfo.InvariantCulture)),
            new("Progress", $"{state.StepsCompleted}/{state.StepsTotal}"),
            new("Started", state.StartedAt.ToString("u", CultureInfo.InvariantCulture)),
            new("Updated", state.UpdatedAt.ToString("u", CultureInfo.InvariantCulture)),
        };
        if (state.Error is not null)
            fields.Add(new ResultField("Error", state.Error));
        if (state.Status is "failed" or "interrupted")
            fields.Add(new ResultField(
                "Next", $"rl library install repair {state.RecipeId} --yes"));
        return new RichProductResult(
            true, fields, ProductPanel("Installer status", fields),
            new LibraryInstallStatus(
                state.RecipeId,
                state.Name,
                state.InstallRoot,
                state.Status,
                state.StageIndex,
                state.StepIndex,
                state.StepsCompleted,
                state.StepsTotal,
                state.StartedAt,
                state.UpdatedAt,
                state.Error,
                state.RecipePath));
    }

    private async Task<ProductCommandResult> InstallRepairAsync(
        LibraryInstallRepairInput input,
        CancellationToken ct)
    {
        var state = await _installer.StateAsync(input.Id.Trim(), ct).ConfigureAwait(false);
        if (state is null)
        {
            return ProductCommandResult.Refusal(
                InstallerErrors.NotInstalled,
                $"No installer record for '{input.Id}'. Run 'rl library install plan RECIPE'.");
        }

        var loaded = LibraryInstallerRecipe.Load(state.RecipePath);
        var plan = await _installer.PlanAsync(loaded, state.InstallRoot, ct).ConfigureAwait(false);
        if (!input.Yes)
            return InstallPreview(plan, "repair");

        var result = await _installer.RepairAsync(loaded, state, ct).ConfigureAwait(false);
        return InstallResult(result with { Action = "repair" });
    }

    private async Task<ProductCommandResult> InstallUninstallAsync(
        LibraryInstallUninstallInput input,
        CancellationToken ct)
    {
        var state = await _installer.StateAsync(input.Id.Trim(), ct).ConfigureAwait(false);
        if (state is null)
        {
            return ProductCommandResult.Refusal(
                InstallerErrors.NotInstalled,
                $"No installer record for '{input.Id}'. Run 'rl library install plan RECIPE'.");
        }

        var result = await _installer.UninstallAsync(state, input.Yes, ct).ConfigureAwait(false);
        var fields = new List<ResultField>
        {
            new("Action", result.Preview ? "install.uninstall.preview" : "install.uninstall"),
            new("Recipe", result.RecipeId),
            new("Status", result.Status),
            new("Install root", result.InstallRoot),
            new(result.Preview ? "Would remove" : "Removed",
                result.Removed.Count.ToString(CultureInfo.InvariantCulture)),
            new("Kept", result.Kept.Count.ToString(CultureInfo.InvariantCulture)),
        };
        if (result.Warning is not null)
            fields.Add(new ResultField("Warning", result.Warning));
        if (result.Next is not null)
            fields.Add(new ResultField("Next", result.Next));

        var rows = result.Removed
            .Select(path => new[]
            {
                ProductPresentation.Cell(result.Preview ? "remove" : "removed", Emphasis.Warning),
                ProductPresentation.Cell(path),
            })
            .Concat(result.Kept.Select(path => new[]
            {
                ProductPresentation.Cell("kept", Emphasis.Muted),
                ProductPresentation.Cell(path),
            }))
            .ToArray();
        var view = new PresentationView(
        [
            new FieldsSection(fields.Select(field =>
                PresentedField.Of(field.Label, field.Value)).ToArray())
            {
                Title = result.Preview ? "Uninstall preview" : "Uninstall",
            },
            new TableSection(["Result", "Path"], rows) { Title = "Paths" },
        ]);
        return new RichProductResult(result.Accepted, fields, view, result)
        {
            Error = result.Accepted
                ? null
                : new ProductError(
                    InstallerErrors.UninstallFailed,
                    result.Warning ?? "The installer uninstall did not complete."),
        };
    }

    private async Task<ProductCommandResult> InstallVerifyAsync(
        LibraryInstallVerifyInput input,
        CancellationToken ct)
    {
        var state = await _installer.StateAsync(input.Id.Trim(), ct).ConfigureAwait(false);
        if (state is null)
        {
            return ProductCommandResult.Refusal(
                InstallerErrors.NotInstalled,
                $"No installer record for '{input.Id}'. Run 'rl library install plan RECIPE'.");
        }

        var verification = await _installer.VerifyAsync(state, ct).ConfigureAwait(false);
        var fields = new List<ResultField>
        {
            new("Action", "install.verify"),
            new("Recipe", verification.RecipeId),
            new("Name", verification.Name ?? verification.RecipeId),
            new("Install root", verification.InstallRoot),
            new("Status", verification.Status),
            new("Clean", verification.Clean ? "yes" : "no"),
            new("Owned files", verification.OwnedFiles.ToString(CultureInfo.InvariantCulture)),
            new("Owned directories",
                verification.OwnedDirectories.ToString(CultureInfo.InvariantCulture)),
            new("Missing", verification.Missing.ToString(CultureInfo.InvariantCulture)),
            new("Modified", verification.Modified.ToString(CultureInfo.InvariantCulture)),
            new("Unowned", verification.Unowned.ToString(CultureInfo.InvariantCulture)),
        };
        if (verification.Unverifiable.Count > 0)
        {
            fields.Add(new ResultField(
                "Unverifiable",
                string.Join("; ", verification.Unverifiable)));
        }

        var rows = verification.Issues.Select(issue => new[]
        {
            ProductPresentation.Cell(issue.Kind,
                issue.Kind is "missing" or "modified" or "unsafe"
                    ? Emphasis.Warning
                    : Emphasis.Muted),
            ProductPresentation.Cell(issue.Path),
            ProductPresentation.Cell(issue.Expected ?? ""),
            ProductPresentation.Cell(issue.Actual ?? ""),
        }).ToArray();
        var view = new PresentationView(
        [
            new FieldsSection(fields.Select(field =>
                PresentedField.Of(field.Label, field.Value)).ToArray())
            {
                Title = "Install verification",
            },
            new TableSection(["Issue", "Path", "Expected", "Actual"], rows)
            {
                Title = "Findings",
            },
        ]);
        return new RichProductResult(verification.Clean, fields, view, verification)
        {
            Error = verification.Clean
                ? null
                : new ProductError(
                    InstallerErrors.VerificationFailed,
                    "The installed files do not match the ownership manifest."),
        };
    }

    private static ProductCommandResult InstallPreview(
        LibraryInstallPlan plan,
        string action)
    {
        var target = action == "repair"
            ? plan.RecipeId
            : plan.RecipePath ?? plan.RecipeId;
        var next = $"rl library install {action} {LibraryText.Quote(target)} --yes";
        var fields = InstallPlanFields(plan);
        fields.Add(new ResultField(
            "Consent",
            "Re-run with --yes to execute the stages and write files."));
        fields.Add(new ResultField("Next", next));
        return new RichProductResult(
            true, fields, InstallPlanPanel(plan, "Installer preview"),
            new LibraryInstallResult(
                false, true, action, plan.RecipeId, plan.InstallRoot, "planned",
                0, plan.Stages.Sum(stage => stage.Steps), null, null, null, null, next));
    }

    private static ProductCommandResult InstallPlanResult(LibraryInstallPlan plan)
    {
        var fields = InstallPlanFields(plan);
        return new RichProductResult(
            true, fields, InstallPlanPanel(plan, "Installer plan"), plan);
    }

    private static List<ResultField> InstallPlanFields(LibraryInstallPlan plan)
    {
        var fields = new List<ResultField>
        {
            new("Recipe", plan.RecipeId),
            new("Name", plan.Name),
            new("Install root", plan.InstallRoot),
            new("Stages", plan.StageCount.ToString(CultureInfo.InvariantCulture)),
            new("Payload", plan.PayloadBytes.ToString(CultureInfo.InvariantCulture)),
            new("Network", plan.NetworkBytes.ToString(CultureInfo.InvariantCulture)),
            new("Existing", plan.Existing ? plan.ExistingStatus ?? "yes" : "no"),
        };
        if (plan.Stages.Any(stage => stage.Irreversible))
            fields.Add(new ResultField(
                "Warning", "At least one stage is marked irreversible."));
        return fields;
    }

    private static PresentationView InstallPlanPanel(
        LibraryInstallPlan plan,
        string title)
    {
        var fields = InstallPlanFields(plan)
            .Select(field => PresentedField.Of(field.Label, field.Value))
            .ToArray();
        var rows = plan.Stages.Select(stage => new[]
        {
            ProductPresentation.Cell(
                (stage.Index + 1).ToString(CultureInfo.InvariantCulture), Emphasis.Muted),
            ProductPresentation.Cell(stage.Name, Emphasis.Info),
            ProductPresentation.Cell(stage.Steps.ToString(CultureInfo.InvariantCulture)),
            ProductPresentation.Cell(stage.Bytes.ToString(CultureInfo.InvariantCulture)),
            ProductPresentation.Cell(stage.Irreversible ? "yes" : "no",
                stage.Irreversible ? Emphasis.Warning : Emphasis.Muted),
            ProductPresentation.Cell(stage.Consent, Emphasis.Muted),
        }).ToArray();
        return new PresentationView(
        [
            new FieldsSection(fields) { Title = title },
            new TableSection(
                ["#", "Stage", "Steps", "Bytes", "Irreversible", "Consent"], rows)
            {
                Title = "Stages",
            },
        ]);
    }

    private static ProductCommandResult InstallResult(LibraryInstallResult result)
    {
        var fields = new List<ResultField>
        {
            new("Action", result.Action),
            new("Recipe", result.RecipeId),
            new("Status", result.Status),
            new("Install root", result.InstallRoot),
            new("Progress", $"{result.StepsCompleted}/{result.StepsTotal}"),
        };
        if (result.GameId is not null)
            fields.Add(new ResultField("Game", result.GameId));
        if (result.ErrorCode is not null)
            fields.Add(new ResultField("Error code", result.ErrorCode));
        if (result.Error is not null)
            fields.Add(new ResultField("Error", result.Error));
        if (result.Warning is not null)
            fields.Add(new ResultField("Warning", result.Warning));
        if (result.Next is not null)
            fields.Add(new ResultField("Next", result.Next));
        else if (result.Status == "succeeded")
            fields.Add(new ResultField("Next", "rl library list"));
        else
            fields.Add(new ResultField(
                "Next", $"rl library install repair {result.RecipeId} --yes"));
        return new RichProductResult(
            result.Accepted, fields,
            ProductPanel(result.Accepted ? "Installer completed" : "Installer failed", fields),
            result)
        {
            Error = result.Accepted
                ? null
                : new ProductError(
                    result.ErrorCode ?? InstallerErrors.StepFailed,
                    result.Error ?? "The installer did not complete."),
        };
    }

    private static PresentationView ProductPanel(
        string title,
        IReadOnlyList<ResultField> fields) =>
        ProductPresentation.Panel(title, fields);
}

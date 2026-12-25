using System.Diagnostics;
using Re.Abi;
using Re.Contracts.Commands;
using Re.GameFamilies.Content;
using Re.GameFamilies.Loaders;
using Re.GameKit;
using Re.Product;
using Re.Vocab.Core;

namespace Re.Module.Recipes;

/// <summary>The one dynamic command source the module contributes. Every command operates on a
/// pack id; adding a pack never adds a compiled command class.</summary>
internal sealed class RecipeCommandSource(
    RecipeRuntime runtime,
    Func<GamePack, IPackageSource>? clients = null,
    IGameLaunchGate? launchGate = null) : IDynamicCommandSource
{
    public string Id => "recipes";

    public string CommandRoot => "recipe";

    public ValueTask<IReadOnlyList<CommandDeclaration>> GetCommandsAsync(
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return ValueTask.FromResult<IReadOnlyList<CommandDeclaration>>(Commands);
    }

    public async ValueTask<object?> ExecuteAsync(
        DynamicCommandInvocation invocation,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        return invocation.CommandId switch
        {
            "recipe/recipe.packs.list" => Packs(invocation),
            "recipe/recipe.packs.validate" => Validate(invocation),
            "recipe/recipe.packs.generations" => await FeedGenerationsAsync(invocation, ct)
                .ConfigureAwait(false),
            "recipe/recipe.packs.check" => await FeedCheckAsync(invocation, ct)
                .ConfigureAwait(false),
            "recipe/recipe.packs.update" => await FeedUpdateAsync(invocation, ct)
                .ConfigureAwait(false),
            "recipe/recipe.packs.rollback" => await FeedRollbackAsync(invocation, ct)
                .ConfigureAwait(false),
            "recipe/recipe.catalog" => Catalog(invocation),
            "recipe/recipe.status" => Status(invocation, ct),
            "recipe/recipe.loader.install" => await LoaderInstallAsync(invocation, ct).ConfigureAwait(false),
            "recipe/recipe.loader.remove" => await LoaderRemoveAsync(invocation, ct).ConfigureAwait(false),
            "recipe/recipe.loader.verify" => LoaderVerify(invocation),
            "recipe/recipe.mods.list" => ModsList(invocation),
            "recipe/recipe.mods.plan" => await ModsPlanAsync(invocation, ct).ConfigureAwait(false),
            "recipe/recipe.mods.install" => await ModsInstallAsync(invocation, ct).ConfigureAwait(false),
            "recipe/recipe.mods.remove" => ModsRemove(invocation),
            "recipe/recipe.mods.search" => await ModsSearchAsync(invocation, ct).ConfigureAwait(false),
            "recipe/recipe.mods.outdated" => await ModsOutdatedAsync(invocation, ct).ConfigureAwait(false),
            "recipe/recipe.mods.update" => await ModsUpdateAsync(invocation, ct).ConfigureAwait(false),
            "recipe/recipe.mods.enable" => await ModsToggleAsync(invocation, true, ct)
                .ConfigureAwait(false),
            "recipe/recipe.mods.disable" => await ModsToggleAsync(invocation, false, ct)
                .ConfigureAwait(false),
            "recipe/recipe.mods.order" => ModsOrder(invocation),
            "recipe/recipe.profiles.list" => ProfilesList(invocation),
            "recipe/recipe.profiles.create" => ProfilesCreate(invocation),
            "recipe/recipe.profiles.use" => ProfilesUse(invocation),
            "recipe/recipe.profiles.delete" => ProfilesDelete(invocation),
            "recipe/recipe.profiles.export" => ProfilesExport(invocation),
            "recipe/recipe.profiles.import" => await ProfilesImportAsync(invocation, ct).ConfigureAwait(false),
            "recipe/recipe.play" => await PlayAsync(invocation, ct).ConfigureAwait(false),
            _ => RecipeActionResult.Failed($"Unknown recipe command '{invocation.CommandId}'."),
        };
    }

    public async ValueTask<IReadOnlyList<CompletionCandidate>> CompleteAsync(
        DynamicCompletionRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();
        if (request.ParameterName == "id")
            return
            [
                .. runtime.Registrations.Select(pack =>
                    new CompletionCandidate(pack.Id, pack.DisplayName)),
            ];
        if (request.ParameterName == "name")
        {
            var packId = Text(request.Request.SiblingValues, "id");
            var pack = runtime.Find(packId);
            if (pack is null)
                return [];
            try
            {
                var context = runtime.InspectContext(pack, ct);
                return
                [
                    .. context.Profiles.List().Select(profile =>
                        new CompletionCandidate(profile.Name,
                            profile.Active ? "active" : null)),
                ];
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException)
            {
                return [];
            }
        }
        return [];
    }

    private object Packs(DynamicCommandInvocation invocation)
    {
        _ = invocation;
        return runtime.Packs
            .Select(pack => new RecipePackRow(
                pack.Id,
                pack.DisplayName,
                pack.Version,
                pack.Family,
                pack.Launch.Default,
                pack.Source.Community,
                pack.Provenance))
            .ToArray();
    }

    private object Catalog(DynamicCommandInvocation invocation)
    {
        var query = Text(invocation.Values, "query")?.Trim();
        var support = Text(invocation.Values, "support")?.Trim();
        var games = runtime.GameCatalog.Games
            .Where(game => string.IsNullOrEmpty(support)
                || string.Equals(game.Support, support, StringComparison.OrdinalIgnoreCase))
            .Where(game => string.IsNullOrEmpty(query)
                || game.Id.Contains(query, StringComparison.OrdinalIgnoreCase)
                || game.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase))
            .Select(game => new RecipeCatalogRow(
                game.Id,
                game.DisplayName,
                game.Community,
                game.Support,
                game.Reason,
                game.Stores,
                game.Loader,
                game.PackId))
            .ToArray();
        return new RecipeCatalogView(games, runtime.GameCatalog.Errors);
    }

    private object Validate(DynamicCommandInvocation invocation)
    {
        _ = invocation;
        var snapshot = runtime.Vocabulary.CreateValidationSnapshot();
        var rows = runtime.Packs
            .Select(pack => new RecipeValidationRow(
                pack.Id,
                pack.DisplayName,
                pack.Validate(snapshot) is { Count: 0 } ? "valid" : "invalid"))
            .ToArray();
        return new RecipeValidationView(
            rows,
            [.. runtime.Catalog.Errors, .. snapshot.ProviderErrors],
            runtime.AllowEffects ? "enabled" : "disabled");
    }

    private async Task<object> FeedGenerationsAsync(
        DynamicCommandInvocation invocation,
        CancellationToken ct)
    {
        _ = invocation;
        var rows = await new RecipePackFeed(
                runtime.Paths.Data,
                runtime.Admission,
                runtime.Vocabulary,
                legacyCacheDirectory: runtime.LegacyPackCacheDirectory)
            .ListAsync(ct)
            .ConfigureAwait(false);
        return new RecipeFeedGenerationView(rows);
    }

    private async Task<object> FeedCheckAsync(
        DynamicCommandInvocation invocation,
        CancellationToken ct)
    {
        var check = await new RecipePackFeed(
                runtime.Paths.Data,
                runtime.Admission,
                runtime.Vocabulary,
                runtime.Http,
                runtime.LegacyPackCacheDirectory)
            .CheckAsync(
                Text(invocation.Values, "source") ?? string.Empty,
                Flag(invocation.Values, "allow-network"),
                ct)
            .ConfigureAwait(false);
        return new RecipeFeedCheckView(check);
    }

    private async Task<object> FeedUpdateAsync(
        DynamicCommandInvocation invocation,
        CancellationToken ct)
    {
        var change = await new RecipePackFeed(
                runtime.Paths.Data,
                runtime.Admission,
                runtime.Vocabulary,
                runtime.Http,
                runtime.LegacyPackCacheDirectory)
            .UpdateAsync(
                Text(invocation.Values, "source") ?? string.Empty,
                Flag(invocation.Values, "allow-write"),
                Flag(invocation.Values, "yes"),
                Flag(invocation.Values, "allow-network"),
                ct)
            .ConfigureAwait(false);
        return new RecipeFeedChangeView(change);
    }

    private async Task<object> FeedRollbackAsync(
        DynamicCommandInvocation invocation,
        CancellationToken ct)
    {
        var change = await new RecipePackFeed(
                runtime.Paths.Data,
                runtime.Admission,
                runtime.Vocabulary,
                legacyCacheDirectory: runtime.LegacyPackCacheDirectory)
            .RollbackAsync(
                Text(invocation.Values, "generation"),
                Flag(invocation.Values, "allow-write"),
                Flag(invocation.Values, "yes"),
                ct)
            .ConfigureAwait(false);
        return new RecipeFeedChangeView(change);
    }

    private object Status(DynamicCommandInvocation invocation, CancellationToken ct)
    {
        var id = Text(invocation.Values, "id");
        if (string.IsNullOrWhiteSpace(id))
        {
            var rows = new List<RecipeStatusRow>();
            foreach (var pack in runtime.Packs)
            {
                ct.ThrowIfCancellationRequested();
                rows.Add(ToStatusRow(runtime.Inspect(pack, ct)));
            }
            return rows;
        }
        var selected = RequirePack(id);
        if (selected is null)
            return RecipeActionResult.Failed($"No game pack named '{id}'.");
        var selectedStatus = runtime.Inspect(selected, ct);
        return new RecipeStatusView(
            ToStatusRow(selectedStatus),
            selectedStatus.Next,
            selectedStatus.LayoutRoot,
            selectedStatus.StoreRoot,
            selectedStatus.App?.BuildId);
    }

    private async Task<object> LoaderInstallAsync(
        DynamicCommandInvocation invocation,
        CancellationToken ct)
    {
        var pack = RequirePack(Text(invocation.Values, "id"));
        if (pack is null)
            return RecipeActionResult.Failed("Name a valid pack id.");
        RecipeInstallResult result;
        try
        {
            result = await runtime.InstallLoaderAsync(
                pack,
                Flag(invocation.Values, "force"),
                Flag(invocation.Values, "allow-network"),
                Flag(invocation.Values, "allow-write"),
                ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (IsPackageFailure(exception))
        {
            return Failure(exception);
        }
        return ToAction(result);
    }

    private async Task<object> LoaderRemoveAsync(
        DynamicCommandInvocation invocation,
        CancellationToken ct)
    {
        var pack = RequirePack(Text(invocation.Values, "id"));
        if (pack is null)
            return RecipeActionResult.Failed("Name a valid pack id.");
        var result = await runtime.RemoveLoaderAsync(
            pack,
            Flag(invocation.Values, "allow-write"),
            ct).ConfigureAwait(false);
        return ToAction(result);
    }

    private object ModsList(DynamicCommandInvocation invocation)
    {
        var pack = RequirePack(Text(invocation.Values, "id"));
        if (pack is null)
            return RecipeActionResult.Failed("Name a valid pack id.");
        var all = Flag(invocation.Values, "all");
        try
        {
            var context = runtime.InspectContext(pack);
            var profiles = context.Profiles;
            var name = profiles.ActiveName;
            if (name is null)
                return Array.Empty<RecipeModRow>();
            var document = profiles.Read(name);
            return document.Packages
                .Where(package => all || package.Enabled)
                .OrderBy(package => package.Key, StringComparer.OrdinalIgnoreCase)
                .Select(package => new RecipeModRow(
                    package.Namespace,
                    package.Name,
                    package.Version,
                    package.Enabled,
                    package.Files.Count,
                    package.ModType,
                    package.InstallRule,
                    package.InstallChoices))
                .ToArray();
        }
        catch (Exception exception) when (exception is IOException
            or InvalidDataException
            or FileNotFoundException)
        {
            return RecipeActionResult.Failed(exception.Message);
        }
    }

    private static IReadOnlyDictionary<string, string>? ParseChoices(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        var choices = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in text.Split(';', StringSplitOptions.RemoveEmptyEntries
            | StringSplitOptions.TrimEntries))
        {
            var split = entry.Split('=', 2);
            if (split.Length != 2
                || string.IsNullOrWhiteSpace(split[0])
                || string.IsNullOrWhiteSpace(split[1])
                || !choices.TryAdd(split[0].Trim(), split[1].Trim()))
            {
                return null;
            }
        }
        return choices.Count == 0 ? null : choices;
    }

    private async Task<object> ModsPlanAsync(
        DynamicCommandInvocation invocation,
        CancellationToken ct)
    {
        var pack = RequirePack(Text(invocation.Values, "id"));
        if (pack is null)
            return RecipeActionResult.Failed("Name a valid pack id.");
        if (!Flag(invocation.Values, "allow-network"))
        {
            return RecipeActionResult.Failed(
                "Install-plan preview needs --allow-network.",
                RecipePackageCodes.Consent);
        }
        var tokens = SplitPackages(Text(invocation.Values, "packages"));
        if (tokens.Count == 0)
            return RecipeActionResult.Failed("Name at least one package.");
        var choices = ParseChoices(Text(invocation.Values, "choices"));
        if (!string.IsNullOrWhiteSpace(Text(invocation.Values, "choices")) && choices is null)
        {
            return RecipeActionResult.Failed(
                "Install choices must be a semicolon-separated group=value list.",
                RecipePackageCodes.Argument);
        }
        var family = runtime.LoaderFamily(pack);
        if (family is null)
        {
            return RecipeActionResult.Failed(
                $"Pack '{pack.Id}' names loader primitive '{pack.Loader.Primitive}', but no "
                + "loader-family provider is registered for it.",
                RecipePackageCodes.Provider);
        }
        if (runtime.SourceDescriptor(pack) is null)
        {
            return RecipeActionResult.Failed(
                $"Pack '{pack.Id}' names package source '{pack.Source.Kind}', but no package "
                + "source provider is registered for it.",
                RecipePackageCodes.Provider);
        }
        var client = clients?.Invoke(pack) ?? runtime.CreateSource(pack);
        using var lease = client as IDisposable;
        PackageResolution resolution;
        try
        {
            resolution = await client.ResolveAsync(
                    tokens,
                    new PackageIdentity(
                        pack.Loader.Package.Owner,
                        pack.Loader.Package.Name),
                    ct)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (IsPackageFailure(exception))
        {
            return Failure(exception);
        }
        if (ValidateLoaderRequirements(pack, resolution.LoaderRequirements) is { } requirement)
            return requirement;

        var warnings = new List<string>(resolution.Warnings);
        var packages = new List<RecipePlanPackage>();
        foreach (var version in resolution.Versions)
        {
            if (IsLoader(pack, version.Namespace, version.Name))
                continue;
            try
            {
                var download = await client.DownloadAsync(version, ct).ConfigureAwait(false);
                var planWarnings = new List<string>();
                var plan = await Task.Run(() => RecipePackageService.PlanPackage(
                    family,
                    download.Bytes,
                    version,
                    pack.Profile.Variant,
                    choices,
                    planWarnings), ct).ConfigureAwait(false);
                warnings.AddRange(planWarnings);
                packages.Add(new RecipePlanPackage(
                    version.Key,
                    version.Version,
                    plan.RuleId,
                    plan.ModType,
                    plan.Installer,
                    plan.PlanHash,
                    plan.NeedsChoice,
                    plan.Choices
                        .Select(group => new RecipePlanChoice(
                            group.Id,
                            group.Label,
                            group.Multiple,
                            group.Options
                                .Select(option => new RecipePlanOption(option.Id, option.Label))
                                .ToArray()))
                        .ToArray(),
                    plan.Files.Select(file => file.Path).ToArray(),
                    planWarnings));
            }
            catch (Exception exception) when (IsPackageFailure(exception))
            {
                return Failure(exception);
            }
        }
        return new RecipePlanView(
            pack.Id,
            packages,
            warnings.Distinct(StringComparer.Ordinal).ToArray());
    }

    private async Task<object> ModsInstallAsync(
        DynamicCommandInvocation invocation,
        CancellationToken ct)
    {
        var pack = RequirePack(Text(invocation.Values, "id"));
        if (pack is null)
            return RecipeActionResult.Failed("Name a valid pack id.");
        if (runtime.EffectfulRefusal(pack) is { } refusal)
            return RecipeActionResult.Failed(refusal);
        if (!Flag(invocation.Values, "allow-network") || !Flag(invocation.Values, "allow-write"))
            return RecipeActionResult.Failed(
                "Mod installation needs both --allow-network and --allow-write.");
        var tokens = SplitPackages(Text(invocation.Values, "packages"));
        if (tokens.Count == 0)
            return RecipeActionResult.Failed("Name at least one package.");
        var choicesText = Text(invocation.Values, "choices");
        IReadOnlyDictionary<string, string>? choices = null;
        if (!string.IsNullOrWhiteSpace(choicesText))
        {
            choices = ParseChoices(choicesText);
            if (choices is null)
                return RecipeActionResult.Failed(
                    "Install choices must be a semicolon-separated group=value list.",
                    RecipePackageCodes.Argument);
        }
        var context = runtime.InspectContext(pack, ct);
        var status = context.Status;
        if (!status.Installed)
            return RecipeActionResult.Failed(
                $"{pack.DisplayName} is not installed in {runtime.StoreName(pack)}.");
        if (status.Running)
            return RecipeActionResult.Failed(
                $"{pack.DisplayName} is running. Close the game before installing mods.");
        if (!status.Loader.Installed)
        {
            var loaderResult = await runtime.InstallLoaderAsync(
                pack, force: false, allowNetwork: true, allowWrite: true, ct)
                .ConfigureAwait(false);
            if (!loaderResult.Succeeded)
                return ToAction(loaderResult);
            context = runtime.InspectContext(pack, ct);
            status = context.Status;
        }

        var client = runtime.CreateSource(pack);
        using var lease = client as IDisposable;
        var family = runtime.LoaderFamily(pack);
        if (family is null)
        {
            return RecipeActionResult.Failed(
                $"Pack '{pack.Id}' names loader primitive '{pack.Loader.Primitive}', but no "
                + "loader-family provider is registered for it.",
                RecipePackageCodes.Provider);
        }
        PackageResolution resolution;
        try
        {
            resolution = await client.ResolveAsync(
                    tokens,
                    new PackageIdentity(
                        pack.Loader.Package.Owner,
                        pack.Loader.Package.Name),
                    ct)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (IsPackageFailure(exception))
        {
            return Failure(exception);
        }
        if (ValidateLoaderRequirements(pack, resolution.LoaderRequirements) is { } requirement)
            return requirement;
        var layout = context.Layout;
        var profiles = context.Profiles;
        var profileName = profiles.EnsureDefaultActive();
        try
        {
            profiles.EnsureActiveLinks();
        }
        catch (Exception exception) when (exception is IOException
            or InvalidDataException
            or InvalidOperationException)
        {
            return RecipeActionResult.Failed(exception.Message);
        }
        var document = profiles.Read(profileName);
        var existing = document.Packages.ToDictionary(
            package => package.Key, StringComparer.OrdinalIgnoreCase);

        var warnings = new List<string>(resolution.Warnings);
        if (runtime.EnsureWineRuntime(pack, status) is { } wine
            && (!wine.Succeeded || wine.Changed))
            warnings.Add("Wine runtime: " + wine.Detail);
        var prepared = new List<(PackageVersion Version, IReadOnlyList<PackageFile> Files)>();
        var installRules = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var modTypes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var planHashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var version in resolution.Versions)
        {
            if (IsLoader(pack, version.Namespace, version.Name))
                continue;
            if (existing.TryGetValue(version.Key, out var current)
                && string.Equals(current.Version, version.Version, StringComparison.Ordinal)
                && FilesIntact(layout, profileName, current))
            {
                existing[version.Key] = current with { Enabled = true };
                continue;
            }
            IReadOnlyList<PackageFile> files;
            try
            {
                var download = await client.DownloadAsync(version, ct).ConfigureAwait(false);
                var plan = await Task.Run(() => RecipePackageService.PlanPackage(
                    family,
                    download.Bytes,
                    version,
                    pack.Profile.Variant,
                    choices,
                    warnings), ct).ConfigureAwait(false);
                if (plan.NeedsChoice)
                {
                    return RecipeActionResult.Failed(
                        $"{version.Key} {version.Version} needs explicit install choices: "
                        + RecipePackageService.ChoiceDescription(plan.Choices),
                        RecipePackageCodes.InstallPlan);
                }
                files = plan.Files;
                installRules[version.Key] = plan.RuleId;
                modTypes[version.Key] = plan.ModType;
                planHashes[version.Key] = plan.PlanHash;
            }
            catch (Exception exception) when (IsPackageFailure(exception))
            {
                return Failure(exception);
            }
            if (files.Count == 0)
            {
                warnings.Add($"{version.Key} contained no installable files.");
                continue;
            }
            prepared.Add((version, files));
        }

        foreach (var (version, files) in prepared)
        {
            existing[version.Key] = new InstalledPackage(
                version.Namespace,
                version.Name,
                version.Version,
                version.Dependencies
                    .Select(dependency => dependency.Specification)
                    .ToArray(),
                true,
                files.Select(file => new ManagedFile(
                    file.Path, FileHash(file.Content))).ToArray())
            {
                InstallRule = installRules.GetValueOrDefault(version.Key, string.Empty),
                ModType = modTypes.GetValueOrDefault(version.Key, string.Empty),
                InstallChoices = RecipePackageService.ChoiceLines(choices),
                InstallPlanHash = planHashes.GetValueOrDefault(version.Key, string.Empty),
            };
        }
        var packages = existing.Values
            .OrderBy(package => package.Key, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var profilePlan = RecipePackageService.PlanProfileFiles(
            profileName,
            layout,
            document,
            packages,
            prepared.ToDictionary(
                item => item.Version.Key,
                item => item.Files,
                StringComparer.OrdinalIgnoreCase),
            family.ConfigRoots);
        var writes = new List<ProfileFileWrite>(profilePlan.Writes)
        {
            new(
                $"profiles/{profileName}/profile.json",
                System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
                    profilePlan.Document, Re.GameKit.AtomicFile.JsonOptions)),
        };
        await profiles.ApplyAsync(
            new ProfileChange(profileName, writes, profilePlan.Deletes), ct).ConfigureAwait(false);
        return new RecipeModChangeView(
            true,
            prepared.Count,
            prepared.Select(item => item.Version.Key).ToArray(),
            warnings);
    }

    private object ModsRemove(DynamicCommandInvocation invocation)
    {
        var pack = RequirePack(Text(invocation.Values, "id"));
        if (pack is null)
            return RecipeActionResult.Failed("Name a valid pack id.");
        if (runtime.EffectfulRefusal(pack) is { } refusal)
            return RecipeActionResult.Failed(refusal);
        if (!Flag(invocation.Values, "allow-write"))
            return RecipeActionResult.Failed("Mod removal needs --allow-write.");
        var tokens = SplitPackages(Text(invocation.Values, "packages"));
        if (tokens.Count == 0)
            return RecipeActionResult.Failed("Name at least one package.");
        try
        {
            var context = runtime.InspectContext(pack);
            var profiles = context.Profiles;
            var result = profiles.Remove(tokens, force: Flag(invocation.Values, "force"));
            return new RecipeModRemoveView(
                true,
                result.Removed,
                result.DisabledDependents,
                result.Kept,
                result.Warnings);
        }
        catch (Exception exception) when (exception is IOException
            or InvalidDataException
            or InvalidOperationException
            or FileNotFoundException)
        {
            return RecipeActionResult.Failed(exception.Message);
        }
    }

    private object LoaderVerify(DynamicCommandInvocation invocation)
    {
        var pack = RequirePack(Text(invocation.Values, "id"));
        if (pack is null)
            return RecipeActionResult.Failed("Name a valid pack id.");
        try
        {
            var status = runtime.InspectContext(pack).Status;
            var loader = status.Loader;
            var unhealthy = loader.Integrity.HasFlag(LoaderIntegrity.Missing)
                || loader.Integrity.HasFlag(LoaderIntegrity.Tampered);
            var healthy = loader.Installed && !unhealthy;
            var warnings = new List<string>();
            if (loader.ExtraFiles.Count > 0)
            {
                warnings.Add(
                    $"{loader.ExtraFiles.Count} unrecorded file(s) exist under the loader's "
                    + "owned directories; they are left alone.");
            }
            return new RecipeLoaderVerifyView(
                pack.Id,
                loader.Installed,
                healthy,
                loader.Version,
                loader.Integrity.ToString(),
                loader.FileCount,
                loader.MissingFiles,
                loader.TamperedFiles,
                loader.ExtraFiles,
                healthy
                    ? $"rl recipe status {pack.Id}"
                    : loader.Installed
                        ? $"rl recipe loader install {pack.Id} --allow-network --allow-write --force"
                        : $"rl recipe loader install {pack.Id} --allow-network --allow-write",
                !loader.Installed
                    ? RecipePackageCodes.LoaderNotInstalled
                    : healthy ? null : RecipePackageCodes.LoaderIntegrity,
                warnings);
        }
        catch (Exception exception) when (IsPackageFailure(exception))
        {
            return Failure(exception);
        }
    }

    private async Task<object> ModsSearchAsync(
        DynamicCommandInvocation invocation,
        CancellationToken ct)
    {
        var pack = RequirePack(Text(invocation.Values, "id"));
        if (pack is null)
            return RecipeActionResult.Failed("Name a valid pack id.");
        if (!Flag(invocation.Values, "allow-network"))
            return RecipeActionResult.Failed(
                "Package search needs --allow-network.", RecipePackageCodes.Consent);
        var query = Text(invocation.Values, "query")?.Trim();
        if (string.IsNullOrWhiteSpace(query))
            return RecipeActionResult.Failed("Name a search query.", RecipePackageCodes.Argument);
        var limit = Number(invocation.Values, "limit", 20);
        try
        {
            var service = new RecipePackageService(runtime, clients);
            var rows = await service.SearchAsync(pack, query, limit, ct).ConfigureAwait(false);
            return new RecipeSearchView(rows);
        }
        catch (Exception exception) when (IsPackageFailure(exception))
        {
            return Failure(exception);
        }
    }

    private async Task<object> ModsOutdatedAsync(
        DynamicCommandInvocation invocation,
        CancellationToken ct)
    {
        var pack = RequirePack(Text(invocation.Values, "id"));
        if (pack is null)
            return RecipeActionResult.Failed("Name a valid pack id.");
        if (!Flag(invocation.Values, "allow-network"))
            return RecipeActionResult.Failed(
                "Outdated checks need --allow-network.", RecipePackageCodes.Consent);
        try
        {
            var service = new RecipePackageService(runtime, clients);
            var rows = await service.OutdatedAsync(pack, ct).ConfigureAwait(false);
            return new RecipeOutdatedView(rows);
        }
        catch (Exception exception) when (IsPackageFailure(exception))
        {
            return Failure(exception);
        }
    }

    private async Task<object> ModsUpdateAsync(
        DynamicCommandInvocation invocation,
        CancellationToken ct)
    {
        var pack = RequirePack(Text(invocation.Values, "id"));
        if (pack is null)
            return RecipeActionResult.Failed("Name a valid pack id.");
        if (runtime.EffectfulRefusal(pack) is { } refusal)
            return RecipeActionResult.Failed(refusal, RecipePackageCodes.Refused);
        if (!Flag(invocation.Values, "allow-network") || !Flag(invocation.Values, "allow-write"))
        {
            return RecipeActionResult.Failed(
                "Mod updates need both --allow-network and --allow-write.",
                RecipePackageCodes.Consent);
        }
        var tokens = SplitPackages(Text(invocation.Values, "packages"));
        var all = Flag(invocation.Values, "all");
        if (!all && tokens.Count == 0)
        {
            return RecipeActionResult.Failed(
                "Name at least one package or pass --all.", RecipePackageCodes.Argument);
        }
        var service = new RecipePackageService(runtime, clients);
        return await service.UpdateAsync(pack, tokens, all, ct).ConfigureAwait(false);
    }

    private async Task<object> ModsToggleAsync(
        DynamicCommandInvocation invocation,
        bool enabled,
        CancellationToken ct)
    {
        var pack = RequirePack(Text(invocation.Values, "id"));
        if (pack is null)
            return RecipeActionResult.Failed("Name a valid pack id.");
        if (runtime.EffectfulRefusal(pack) is { } refusal)
            return RecipeActionResult.Failed(refusal, RecipePackageCodes.Refused);
        if (!Flag(invocation.Values, "allow-write"))
        {
            return RecipeActionResult.Failed(
                "Changing package state needs --allow-write.", RecipePackageCodes.Consent);
        }
        var tokens = SplitPackages(Text(invocation.Values, "packages"));
        if (tokens.Count == 0)
            return RecipeActionResult.Failed("Name at least one package.", RecipePackageCodes.Argument);
        var service = new RecipePackageService(runtime, clients);
        return await service.SetEnabledAsync(
            pack, tokens, enabled, Flag(invocation.Values, "force"), ct).ConfigureAwait(false);
    }

    private object ModsOrder(DynamicCommandInvocation invocation)
    {
        var pack = RequirePack(Text(invocation.Values, "id"));
        if (pack is null)
            return RecipeActionResult.Failed("Name a valid pack id.");
        var family = runtime.LoaderFamily(pack);
        if (family is null)
        {
            return RecipeActionResult.Failed(
                $"Pack '{pack.Id}' names loader primitive '{pack.Loader.Primitive}', but no "
                + "loader-family provider is registered for it.",
                RecipePackageCodes.Provider);
        }
        try
        {
            var context = runtime.InspectContext(pack);
            var profiles = context.Profiles;
            var profileName = profiles.ActiveName;
            var requested = Text(invocation.Values, "order");
            if (string.IsNullOrWhiteSpace(requested))
            {
                if (profileName is null)
                    return new RecipeOrderView(pack.Id, null, []);
                var document = profiles.Read(profileName);
                return new RecipeOrderView(
                    pack.Id,
                    profileName,
                    OrderRows(pack, document));
            }
            if (!Flag(invocation.Values, "allow-write"))
                return RecipeActionResult.Failed("Changing the load order needs --allow-write.");
            if (!Flag(invocation.Values, "yes"))
                return RecipeActionResult.Failed("Changing the load order needs --yes.");
            if (runtime.EffectfulRefusal(pack) is { } refusal)
                return RecipeActionResult.Failed(refusal, RecipePackageCodes.Refused);
            if (context.Status.Running)
                return RecipeActionResult.Failed(
                    $"{pack.DisplayName} is running. Close the game before changing packages.",
                    RecipePackageCodes.GameRunning);
            profileName ??= profiles.EnsureDefaultActive();
            var tokens = SplitPackages(requested);
            if (tokens.Count == 0)
                return RecipeActionResult.Failed("Name at least one package in the order.");
            RecipeContent.SetValidatedOrder(pack, profiles, profileName, tokens);
            return new RecipeOrderView(pack.Id, profileName, OrderRows(
                pack, profiles.Read(profileName)));
        }
        catch (ContentCapabilityException exception)
        {
            return RecipeActionResult.Failed(exception.Message);
        }
        catch (Exception exception) when (exception is IOException
            or InvalidDataException
            or InvalidOperationException
            or FileNotFoundException)
        {
            return RecipeActionResult.Failed(exception.Message);
        }
    }

    private static IReadOnlyList<RecipeOrderRow> OrderRows(GamePack pack, ProfileDocument document)
    {
        var byKey = document.Packages
            .Where(package => !RecipePackageService.IsLoader(
                pack, package.Namespace, package.Name))
            .ToDictionary(package => package.Key, StringComparer.OrdinalIgnoreCase);
        return ProfileOrder.Effective(document)
            .Where(byKey.ContainsKey)
            .Select((key, index) =>
            {
                var package = byKey[key];
                return new RecipeOrderRow(
                    index,
                    package.Key,
                    package.Version,
                    package.ModType,
                    package.InstallRule);
            })
            .ToArray();
    }

    /// <summary>Refuses a resolution that asks for a loader identity the pack does not pin. Exact
    /// duplicates are collapsed so one dependency cannot name the same requirement twice.</summary>
    internal static RecipeActionResult? ValidateLoaderRequirements(
        GamePack pack,
        IReadOnlyList<PackageDependency> requirements)
    {
        ArgumentNullException.ThrowIfNull(pack);
        ArgumentNullException.ThrowIfNull(requirements);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var requirement in requirements)
        {
            var identity = $"{requirement.Key}@{requirement.Version ?? "*"}";
            if (!seen.Add(identity))
                continue;
            var samePackage =
                string.Equals(
                    requirement.Namespace,
                    pack.Loader.Package.Owner,
                    StringComparison.OrdinalIgnoreCase)
                && string.Equals(
                    requirement.Name,
                    pack.Loader.Package.Name,
                    StringComparison.OrdinalIgnoreCase);
            var sameVersion = requirement.Version is null
                || string.Equals(
                    requirement.Version,
                    pack.Loader.Package.Version,
                    StringComparison.Ordinal);
            if (samePackage && sameVersion)
                continue;
            return RecipeActionResult.Failed(
                $"The package resolution requires loader '{requirement.Key}"
                + $"{(requirement.Version is null ? string.Empty : "@" + requirement.Version)}', "
                + $"but pack '{pack.Id}' pins "
                + $"'{pack.Loader.Package.Owner}/{pack.Loader.Package.Name}"
                + $"@{pack.Loader.Package.Version}'.",
                RecipePackageCodes.LoaderRequirement);
        }
        return null;
    }

    private static RecipeActionResult Failure(Exception exception) =>
        RecipeActionResult.Failed(
            exception.Message, RecipePackageService.CodeFor(exception));

    private static bool IsPackageFailure(Exception exception) =>
        exception is PackageSourceException
            or IOException
            or InvalidDataException
            or InvalidOperationException
            or UnauthorizedAccessException
            or PathSafetyException;

    private static int Number(
        IReadOnlyDictionary<string, object?> values,
        string name,
        int fallback)
    {
        var text = Text(values, name);
        return int.TryParse(
            text,
            System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture,
            out var value)
            ? value
            : fallback;
    }

    private object ProfilesList(DynamicCommandInvocation invocation)
    {
        var pack = RequirePack(Text(invocation.Values, "id"));
        if (pack is null)
            return RecipeActionResult.Failed("Name a valid pack id.");
        try
        {
            var profiles = ProfilesFor(pack);
            return profiles.List()
                .Select(profile => new RecipeProfileRow(
                    profile.Name,
                    profile.Active,
                    profile.Packages,
                    profile.Enabled))
                .ToArray();
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException)
        {
            return RecipeActionResult.Failed(exception.Message);
        }
    }

    private object ProfilesCreate(DynamicCommandInvocation invocation)
    {
        var pack = RequirePack(Text(invocation.Values, "id"));
        if (pack is null)
            return RecipeActionResult.Failed("Name a valid pack id.");
        if (runtime.EffectfulRefusal(pack) is { } refusal)
            return RecipeActionResult.Failed(refusal);
        if (!Flag(invocation.Values, "yes"))
            return RecipeActionResult.Failed("Creating a profile needs --yes.");
        var name = Text(invocation.Values, "name");
        if (string.IsNullOrWhiteSpace(name))
            return RecipeActionResult.Failed("Name a profile.");
        try
        {
            var profiles = ProfilesFor(pack);
            var profile = profiles.Create(name);
            return new RecipeProfileResultView(true, profile.Name, profile.Active);
        }
        catch (Exception exception) when (exception is IOException
            or InvalidDataException
            or InvalidOperationException)
        {
            return RecipeActionResult.Failed(exception.Message);
        }
    }

    private object ProfilesUse(DynamicCommandInvocation invocation)
    {
        var pack = RequirePack(Text(invocation.Values, "id"));
        if (pack is null)
            return RecipeActionResult.Failed("Name a valid pack id.");
        if (runtime.EffectfulRefusal(pack) is { } refusal)
            return RecipeActionResult.Failed(refusal);
        if (!Flag(invocation.Values, "yes"))
            return RecipeActionResult.Failed("Switching profiles needs --yes.");
        var name = Text(invocation.Values, "name");
        if (string.IsNullOrWhiteSpace(name))
            return RecipeActionResult.Failed("Name a profile.");
        try
        {
            var profiles = ProfilesFor(pack);
            var result = profiles.Activate(name, adopt: Flag(invocation.Values, "adopt"));
            return new RecipeProfileResultView(true, result.Profile.Name, true);
        }
        catch (Exception exception) when (exception is IOException
            or InvalidDataException
            or InvalidOperationException
            or FileNotFoundException)
        {
            return RecipeActionResult.Failed(exception.Message);
        }
    }

    private object ProfilesDelete(DynamicCommandInvocation invocation)
    {
        var pack = RequirePack(Text(invocation.Values, "id"));
        if (pack is null)
            return RecipeActionResult.Failed("Name a valid pack id.");
        if (runtime.EffectfulRefusal(pack) is { } refusal)
            return RecipeActionResult.Failed(refusal);
        if (!Flag(invocation.Values, "yes"))
            return RecipeActionResult.Failed("Deleting a profile needs --yes.");
        var name = Text(invocation.Values, "name");
        if (string.IsNullOrWhiteSpace(name))
            return RecipeActionResult.Failed("Name a profile.");
        try
        {
            var profiles = ProfilesFor(pack);
            profiles.Delete(name);
            return new RecipeProfileResultView(true, name, false);
        }
        catch (Exception exception) when (exception is IOException
            or InvalidDataException
            or InvalidOperationException
            or DirectoryNotFoundException)
        {
            return RecipeActionResult.Failed(exception.Message);
        }
    }

    private object ProfilesExport(DynamicCommandInvocation invocation)
    {
        var pack = RequirePack(Text(invocation.Values, "id"));
        if (pack is null)
            return RecipeActionResult.Failed("Name a valid pack id.");
        if (!Flag(invocation.Values, "allow-write"))
            return RecipeActionResult.Failed("Exporting a profile needs --allow-write.");
        var name = Text(invocation.Values, "name");
        var file = Text(invocation.Values, "file");
        if (string.IsNullOrWhiteSpace(name))
            return RecipeActionResult.Failed("Name a profile.");
        if (string.IsNullOrWhiteSpace(file))
            return RecipeActionResult.Failed("Name a destination archive file.");
        try
        {
            var context = runtime.InspectContext(pack);
            var document = context.Profiles.Read(name);
            var archive = RecipeProfileArchive.Capture(pack, name, document, context.Layout);
            var target = Path.GetFullPath(file);
            var directory = Path.GetDirectoryName(target);
            var fileName = Path.GetFileName(target);
            if (string.IsNullOrEmpty(directory) || string.IsNullOrEmpty(fileName))
                throw new IOException("The export destination must name a file.");
            using (var set = new ConfinedFileSet(directory))
            {
                set.Write(
                    fileName,
                    System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
                        archive, RecipeProfileArchiveJson.Options));
                set.Commit();
            }
            return new RecipeProfileArchiveView(
                true,
                "exported",
                name,
                archive.Packages?.Count ?? 0,
                archive.Files?.Count ?? 0,
                target);
        }
        catch (Exception exception) when (exception is IOException
            or InvalidDataException
            or InvalidOperationException
            or UnauthorizedAccessException
            or PathSafetyException)
        {
            return RecipeActionResult.Failed(exception.Message);
        }
    }

    private async Task<object> ProfilesImportAsync(
        DynamicCommandInvocation invocation,
        CancellationToken ct)
    {
        var pack = RequirePack(Text(invocation.Values, "id"));
        if (pack is null)
            return RecipeActionResult.Failed("Name a valid pack id.");
        if (runtime.EffectfulRefusal(pack) is { } refusal)
            return RecipeActionResult.Failed(refusal);
        if (!Flag(invocation.Values, "allow-write"))
            return RecipeActionResult.Failed("Importing a profile needs --allow-write.");
        if (!Flag(invocation.Values, "yes"))
            return RecipeActionResult.Failed("Importing a profile needs --yes.");
        var file = Text(invocation.Values, "file");
        if (string.IsNullOrWhiteSpace(file))
            return RecipeActionResult.Failed("Name a source archive file.");
        try
        {
            var bytes = File.ReadAllBytes(Path.GetFullPath(file));
            if (bytes.LongLength > RecipeProfileArchive.MaximumTotalBytes * 2)
            {
                return RecipeActionResult.Failed(
                    "The archive is larger than the portable profile limit.");
            }
            var archive = System.Text.Json.JsonSerializer.Deserialize<RecipeProfileArchive>(
                bytes, RecipeProfileArchiveJson.Options)
                ?? throw new InvalidDataException("The profile archive is empty.");
            var requestedName = Text(invocation.Values, "name");
            var name = string.IsNullOrWhiteSpace(requestedName) ? archive.Name : requestedName;
            var errors = archive.Validate(pack.Id, pack.Family, name);
            if (errors.Count > 0)
                return RecipeActionResult.Failed(string.Join("; ", errors));

            var context = runtime.InspectContext(pack);
            var profiles = context.Profiles;
            var existing = profiles.List().FirstOrDefault(profile => string.Equals(
                profile.Name, name, StringComparison.Ordinal));
            if (existing is not null)
            {
                if (!Flag(invocation.Values, "replace"))
                {
                    return RecipeActionResult.Failed(
                        $"Profile '{name}' already exists. Re-run with --replace to replace it.");
                }
                if (existing.Active)
                {
                    return RecipeActionResult.Failed(
                        $"Profile '{name}' is active. Switch to another profile before replacing it.");
                }
            }

            var decoded = archive.DecodeFiles();
            var writes = decoded
                .Select(file => new ProfileFileWrite(
                    $"profiles/{name}/{file.Path}", file.Bytes))
                .ToList();
            var document = new ProfileDocument(archive.Packages!)
            {
                Name = name,
                LoadOrder = ProfileOrder.Reconcile(
                    new ProfileDocument(archive.Packages!),
                    archive.LoadOrder),
            };
            if (profiles is not ContentProfiles contentProfiles)
            {
                throw new InvalidOperationException(
                    "The configured profile store does not support transactional profile import.");
            }
            await contentProfiles.ImportFilesAsync(
                    name,
                    document,
                    writes,
                    overwrite: existing is not null,
                    includeSeed: true,
                    ct)
                .ConfigureAwait(false);
            return new RecipeProfileArchiveView(
                true,
                "imported",
                name,
                archive.Packages?.Count ?? 0,
                archive.Files?.Count ?? 0,
                Path.GetFullPath(file));
        }
        catch (Exception exception) when (exception is IOException
            or InvalidDataException
            or InvalidOperationException
            or UnauthorizedAccessException
            or System.Text.Json.JsonException
            or AggregateException)
        {
            return RecipeActionResult.Failed(exception.Message);
        }
    }

    private async Task<object> PlayAsync(
        DynamicCommandInvocation invocation,
        CancellationToken ct)
    {
        var pack = RequirePack(Text(invocation.Values, "id"));
        if (pack is null)
            return RecipeActionResult.Failed("Name a valid pack id.");
        if (pack.Launch.Default is not ("direct" or "direct-script" or "loader")
            && !RecipeRuntime.IsStoreHandoff(pack))
        {
            return RecipeActionResult.Failed(
                $"Pack '{pack.Id}' defaults to '{pack.Launch.Default}', which this runtime does "
                + "not implement.");
        }
        if (RecipeRuntime.StoreOf(pack) is { } declaredStore
            && runtime.StoreIntegration(pack) is null)
        {
            return RecipeActionResult.Failed(
                $"Pack '{pack.Id}' names store kind '{declaredStore.Kind}', but no store "
                + "integration provider is registered for it.");
        }
        var status = runtime.Inspect(pack, ct);
        if (!status.Installed)
        {
            return RecipeActionResult.Failed(
                $"{pack.DisplayName} is not installed in {runtime.StoreName(pack)}.");
        }
        if (status.Running)
            return RecipeActionResult.Failed($"{pack.DisplayName} is already running.");
        if (status.ProfileCount > 0 && status.ActiveProfile is null)
        {
            return RecipeActionResult.Failed(
                $"Named profiles exist for pack '{pack.Id}' but none is active. Activate one with "
                + $"'rl recipe profiles use {pack.Id} <name> --yes' before launching.");
        }
        if (status.ActiveProfile is { } activeProfile
            && RecipeInstallLaunch.ProfileLaunchRefusal(runtime, pack, status, activeProfile)
                is { } profileRefusal)
        {
            return RecipeActionResult.Failed(profileRefusal);
        }
        var args = CommandLine.Split(Text(invocation.Values, "args"));
        var warnings = new List<string>();
        if (!status.Loader.Installed)
        {
            warnings.Add(RecipeRuntime.IsUnmanagedLoader(status.Loader)
                ? "The loader is not Rook-managed; mods will load through the existing loader."
                : "The loader is not installed; mods will not load.");
        }
        if (pack.Launch.Default is "direct" or "direct-script" or "loader")
        {
            var plan = RecipeRuntime.PlanDirect(
                pack,
                status.GameDirectory,
                status.Loader.Installed,
                args,
                runtime.StoreIntegration(pack),
                status.App);
            if (plan is null)
            {
                return RecipeActionResult.Failed(
                    $"Pack '{pack.Id}' has no executable for this platform.");
            }
            if (!Flag(invocation.Values, "allow-launch"))
            {
                return new RecipePlayView(
                    false,
                    "preview",
                    plan.Command,
                    null,
                    $"rl recipe play {pack.Id} --allow-launch",
                    WarningText(warnings));
            }
            if (runtime.EffectfulRefusal(pack) is { } refusal)
                return RecipeActionResult.Failed(refusal);
            if (await PrepareLaunchAsync(pack, warnings, ct).ConfigureAwait(false) is { } blocked)
                return blocked;
            if (EnsureLaunchStillCurrent(pack, status, ct) is { } changed)
                return changed;
            if (plan.Mode == "direct-script"
                && RecipeRuntime.MakeLaunchScriptExecutable(pack, status) is { } scriptError)
            {
                return RecipeActionResult.Failed(
                    $"Could not make the launch script executable: {scriptError}");
            }
            if (!RecipeRuntime.IsRegularFile(plan.Program)
                || plan.Mode == "direct-script"
                && !RecipeRuntime.IsRegularFile(Path.Combine(status.GameDirectory!, plan.Arguments[0])))
            {
                return RecipeActionResult.Failed(
                    "The launch target is missing, a directory or a link; refusing to start it.");
            }
            var start = new ProcessStartInfo(plan.Program)
            {
                UseShellExecute = false,
                WorkingDirectory = plan.WorkingDirectory,
            };
            foreach (var argument in plan.Arguments)
                start.ArgumentList.Add(argument);
            start.Environment.Clear();
            foreach (var (key, value) in RecipeRuntime.SafeEnvironment())
                start.Environment[key] = value;
            foreach (var (key, value) in plan.Environment)
                start.Environment[key] = value;
            try
            {
                using var process = Process.Start(start);
                var started = process is not null;
                return new RecipePlayView(
                    started,
                    started ? plan.Mode : "refused",
                    plan.Command,
                    started ? null : "The game process did not start.",
                    "rl recipe status " + pack.Id,
                    WarningText(warnings));
            }
            catch (Exception exception) when (exception is System.ComponentModel.Win32Exception
                or InvalidOperationException
                or IOException)
            {
                return new RecipePlayView(
                    false,
                    "refused",
                    plan.Command,
                    exception.Message,
                    "rl recipe status " + pack.Id,
                    WarningText(warnings));
            }
        }

        var store = runtime.StoreIntegration(pack);
        var storeAppId = RecipeRuntime.StoreIdOf(pack);
        if (store is null || string.IsNullOrWhiteSpace(storeAppId))
            return RecipeActionResult.Failed($"Pack '{pack.Id}' declares no store.");
        if (!store.IsAvailable)
            return RecipeActionResult.Failed($"The {store.DisplayName} client was not found.");
        var request = new StoreLaunchRequest(storeAppId, args);
        string command;
        try
        {
            command = store.BuildLaunchCommand(request).CommandLine;
        }
        catch (Exception exception) when (exception is InvalidOperationException
            or ArgumentException)
        {
            return RecipeActionResult.Failed(exception.Message);
        }
        if (!Flag(invocation.Values, "allow-launch"))
        {
            return new RecipePlayView(
                false,
                "preview",
                command,
                null,
                $"rl recipe play {pack.Id} --allow-launch",
                WarningText(warnings));
        }
        if (runtime.EffectfulRefusal(pack) is { } storeRefusal)
            return RecipeActionResult.Failed(storeRefusal);
        if (await PrepareLaunchAsync(pack, warnings, ct).ConfigureAwait(false) is { } storeBlocked)
            return storeBlocked;
        if (EnsureLaunchStillCurrent(pack, status, ct) is { } storeChanged)
            return storeChanged;
        var result = await store.LaunchAsync(request, ct).ConfigureAwait(false);
        return new RecipePlayView(
            result.Started,
            result.Started ? "external-handoff" : "refused",
            command,
            result.Started
                ? null
                : string.IsNullOrWhiteSpace(result.Error)
                    ? $"{store.DisplayName} did not accept the launch."
                    : result.Error,
            result.Started ? "rl recipe status " + pack.Id : "rl recipe status " + pack.Id,
            WarningText(warnings));
    }

    private async Task<RecipeActionResult?> PrepareLaunchAsync(
        GamePack pack,
        List<string> warnings,
        CancellationToken ct)
    {
        if (launchGate is null)
            return null;
        LaunchGateDecision decision;
        try
        {
            decision = await launchGate
                .PrepareLaunchAsync(pack.EcosystemId, ContentInstanceIds.Single, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            var next = $"rl recipe status {pack.Id}";
            return new RecipeActionResult(
                false,
                $"{exception.Message} Run: {next}",
                [],
                RecipePackageCodes.LaunchGateFailed,
                next);
        }
        warnings.AddRange(decision.Warnings);
        if (decision.Allowed)
            return null;
        var gateNext = string.IsNullOrWhiteSpace(decision.Next)
            ? $"rl recipe status {pack.Id}"
            : decision.Next;
        var reason = string.IsNullOrWhiteSpace(decision.BlockingReason)
            ? "The platform launch gate blocked this launch."
            : decision.BlockingReason;
        return new RecipeActionResult(
            false,
            $"{reason} Run: {gateNext}",
            decision.Warnings,
            RecipePackageCodes.LaunchBlocked,
            gateNext);
    }

    private RecipeActionResult? EnsureLaunchStillCurrent(
        GamePack pack,
        RecipePackStatus before,
        CancellationToken ct)
    {
        if (launchGate is null)
            return null;
        var after = runtime.Inspect(pack, ct);
        if (after.Installed
            && !after.Running
            && string.Equals(
                after.ActiveProfile?.Name,
                before.ActiveProfile?.Name,
                StringComparison.Ordinal)
            && after.Loader.Installed == before.Loader.Installed
            && string.Equals(after.GameDirectory, before.GameDirectory, StringComparison.Ordinal))
        {
            return null;
        }
        return RecipeActionResult.Failed(
            "The launch subject or active profile changed after approval while the launch gate "
            + "was pending; preview the launch again.",
            RecipePackageCodes.LaunchBlocked);
    }

    private static string? WarningText(IReadOnlyList<string> warnings) =>
        warnings.Count == 0 ? null : string.Join(" ", warnings);

    private IContentProfiles ProfilesFor(GamePack pack) =>
        runtime.InspectContext(pack).Profiles;

    private GamePack? RequirePack(string? id) => runtime.Find(id);

    private static bool IsLoader(GamePack pack, string @namespace, string name) =>
        string.Equals(@namespace, pack.Loader.Package.Owner, StringComparison.OrdinalIgnoreCase)
        && string.Equals(name, pack.Loader.Package.Name, StringComparison.OrdinalIgnoreCase);

    private static bool FilesIntact(
        LoaderLayout layout,
        string profileName,
        InstalledPackage package) =>
        package.Files.All(file =>
        {
            var path = Path.Combine(layout.ProfileRoot(profileName), file.Path);
            return File.Exists(path)
                && string.Equals(FileHash(path), file.Sha256, StringComparison.Ordinal);
        });

    private static string FileHash(string path) => AtomicFile.Sha256File(path);

    private static string FileHash(byte[] content) => AtomicFile.Sha256(content);

    private static IReadOnlyList<string> SplitPackages(string? text) =>
        string.IsNullOrWhiteSpace(text)
            ? []
            : text.Split([',', ' ', '\t', '\r', '\n'],
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string? Text(IReadOnlyDictionary<string, object?> values, string name) =>
        values.TryGetValue(name, out var value) && value is not null
            ? value as string ?? value.ToString()
            : null;

    private static bool Flag(IReadOnlyDictionary<string, object?> values, string name) =>
        values.TryGetValue(name, out var value) && value is true;

    private static RecipeStatusRow ToStatusRow(RecipePackStatus status)
    {
        var declared = RecipeRuntime.StoreOf(status.Pack);
        return new(
            status.Pack.Id,
            status.Pack.DisplayName,
            declared?.Kind,
            declared?.AppId.Value,
            status.StoreFound,
            status.Installed,
            status.Loader.Installed,
            status.Loader.Version,
            status.ActiveProfile?.Name,
            status.EnabledMods,
            status.Running,
            status.Next);
    }

    private static object ToAction(RecipeInstallResult result) =>
        new RecipeActionView(
            result.Succeeded,
            result.WasRefused,
            result.Detail,
            result.Version,
            result.Warnings,
            result.WasRefused ? RecipePackageCodes.Refused : null);

    private static readonly CommandDeclaration[] Commands =
    [
        Decl("recipe/recipe.packs.list", "List bundled game packs", "recipe.pack-list@1"),
        Decl("recipe/recipe.packs.validate", "Validate bundled game packs", "recipe.validation@1"),
        Decl("recipe/recipe.packs.generations", "List signed pack feed generations",
            "recipe.feed-generations@1"),
        Decl("recipe/recipe.packs.check", "Check a signed pack feed without activating it",
            "recipe.feed-check@1",
            Arg("source", "Feed directory, release archive or HTTPS URL"),
            FlagDecl("allow-network", "Allow an HTTPS feed download")),
        Decl("recipe/recipe.packs.update", "Activate a signed pack feed generation",
            "recipe.feed-change@1",
            Arg("source", "Feed directory, release archive or HTTPS URL"),
            FlagDecl("allow-network", "Allow an HTTPS feed download"),
            FlagDecl("allow-write", "Allow writing the launcher data directory"),
            FlagDecl("yes", "Confirm the feed activation", ParamEffect.Write)),
        Decl("recipe/recipe.packs.rollback", "Activate a previous signed pack feed generation",
            "recipe.feed-change@1",
            Arg("generation", "Generation id, or omit for the previous generation",
                required: false),
            FlagDecl("allow-write", "Allow writing the launcher data directory"),
            FlagDecl("yes", "Confirm the feed rollback", ParamEffect.Write)),
        Decl("recipe/recipe.catalog", "List every game in the registered source catalogs and its pack support",
            "recipe.catalog@1",
            Arg("query", "Filter by id or display name", required: false),
            OptionDecl("support", "Only pack, curated or catalog entries")),
        Decl("recipe/recipe.status", "Show local pack status", "recipe.status@1",
            Arg("id", "Pack id, or omit for every pack", required: false,
                completer: "recipe.pack-id")),
        Decl("recipe/recipe.loader.install", "Install a pack's loader", "recipe.loader@1",
            Arg("id", "Pack id", completer: "recipe.pack-id"),
            FlagDecl("allow-network", "Allow the loader download"),
            FlagDecl("allow-write", "Allow writing loader files"),
            FlagDecl("force", "Take ownership of existing loader files")),
        Decl("recipe/recipe.loader.remove", "Remove a pack's loader", "recipe.loader@1",
            Arg("id", "Pack id", completer: "recipe.pack-id"),
            FlagDecl("allow-write", "Allow deleting loader files")),
        Decl("recipe/recipe.mods.list", "List packages in the active profile", "recipe.mod-list@1",
            Arg("id", "Pack id", completer: "recipe.pack-id"),
            FlagDecl("all", "Include disabled packages")),
        Decl("recipe/recipe.mods.plan",
            "Preview an install plan and its choices without writing", "recipe.mod-plan@1",
            Arg("id", "Pack id", completer: "recipe.pack-id"),
            Arg("packages", "Comma-separated package specs"),
            OptionDecl("choices", "Preview answers as group=value; separated by semicolons"),
            FlagDecl("allow-network", "Allow package-source requests")),
        Decl("recipe/recipe.mods.install", "Install packages and their dependencies", "recipe.mod-change@1",
            Arg("id", "Pack id", completer: "recipe.pack-id"),
            Arg("packages", "Comma-separated package specs"),
            OptionDecl("choices", "Headless install answers as group=value; separated by semicolons"),
            FlagDecl("allow-network", "Allow package-source requests"),
            FlagDecl("allow-write", "Allow writing profile files")),
        Decl("recipe/recipe.mods.remove", "Remove packages from the active profile", "recipe.mod-change@1",
            Arg("id", "Pack id", completer: "recipe.pack-id"),
            Arg("packages", "Comma-separated package specs"),
            FlagDecl("allow-write", "Allow deleting profile files"),
            FlagDecl("force", "Remove a package with dependent packages")),
        Decl("recipe/recipe.mods.search", "Search the pack's package source for packages", "recipe.mod-search@1",
            Arg("id", "Pack id", completer: "recipe.pack-id"),
            Arg("query", "Search text"),
            IntOptionDecl("limit", "Maximum hits, 1-100 (default 20)"),
            FlagDecl("allow-network", "Allow package-source requests")),
        Decl("recipe/recipe.mods.outdated", "List installed packages with a newer release",
            "recipe.mod-outdated@1",
            Arg("id", "Pack id", completer: "recipe.pack-id"),
            FlagDecl("allow-network", "Allow package-source requests")),
        Decl("recipe/recipe.mods.update", "Update installed packages to their latest release",
            "recipe.mod-update@1",
            Arg("id", "Pack id", completer: "recipe.pack-id"),
            Arg("packages", "Comma-separated installed packages", required: false),
            FlagDecl("all", "Update every installed package"),
            FlagDecl("allow-network", "Allow package-source requests"),
            FlagDecl("allow-write", "Allow writing profile files"),
            FlagDecl("yes", "Confirm the update", ParamEffect.Write)),
        Decl("recipe/recipe.mods.enable", "Enable installed packages", "recipe.mod-toggle@1",
            Arg("id", "Pack id", completer: "recipe.pack-id"),
            Arg("packages", "Comma-separated installed packages"),
            FlagDecl("force", "Also enable dependent packages"),
            FlagDecl("allow-write", "Allow writing the profile"),
            FlagDecl("yes", "Confirm the change", ParamEffect.Write)),
        Decl("recipe/recipe.mods.disable", "Disable installed packages", "recipe.mod-toggle@1",
            Arg("id", "Pack id", completer: "recipe.pack-id"),
            Arg("packages", "Comma-separated installed packages"),
            FlagDecl("force", "Also disable dependent packages"),
            FlagDecl("allow-write", "Allow writing the profile"),
            FlagDecl("yes", "Confirm the change", ParamEffect.Write)),
        Decl("recipe/recipe.mods.order", "Show or replace the active profile load order",
            "recipe.mod-order@1",
            Arg("id", "Pack id", completer: "recipe.pack-id"),
            OptionDecl("order", "Comma-separated complete enabled package order"),
            FlagDecl("allow-write", "Allow writing the profile"),
            FlagDecl("yes", "Confirm the order", ParamEffect.Write)),
        Decl("recipe/recipe.loader.verify", "Verify the installed loader's files", "recipe.loader-verify@1",
            Arg("id", "Pack id", completer: "recipe.pack-id")),
        Decl("recipe/recipe.profiles.list", "List profiles", "recipe.profile-list@1",
            Arg("id", "Pack id", completer: "recipe.pack-id")),
        Decl("recipe/recipe.profiles.create", "Create a profile", "recipe.profile@1",
            Arg("id", "Pack id", completer: "recipe.pack-id"),
            Arg("name", "Profile name", dependencies: ["id"]),
            FlagDecl("yes", "Confirm the write", ParamEffect.Write)),
        Decl("recipe/recipe.profiles.use", "Activate a profile", "recipe.profile@1",
            Arg("id", "Pack id", completer: "recipe.pack-id"),
            Arg("name", "Profile name", dependencies: ["id"]),
            FlagDecl("yes", "Confirm the switch", ParamEffect.Write),
            FlagDecl("adopt", "Move unmanaged game content into the profile")),
        Decl("recipe/recipe.profiles.delete", "Delete an inactive profile", "recipe.profile@1",
            Arg("id", "Pack id", completer: "recipe.pack-id"),
            Arg("name", "Profile name", dependencies: ["id"]),
            FlagDecl("yes", "Confirm the deletion", ParamEffect.Delete)),
        Decl("recipe/recipe.profiles.export", "Export one profile with its owned bytes",
            "recipe.profile-archive@1",
            Arg("id", "Pack id", completer: "recipe.pack-id"),
            Arg("name", "Profile name", dependencies: ["id"]),
            Arg("file", "Destination .rlprofile file"),
            FlagDecl("allow-write", "Allow writing the archive file")),
        Decl("recipe/recipe.profiles.import", "Import one profile archive",
            "recipe.profile-archive@1",
            Arg("id", "Pack id", completer: "recipe.pack-id"),
            Arg("file", "Source .rlprofile file"),
            OptionDecl("name", "Target profile name; defaults to the archive name"),
            FlagDecl("allow-write", "Allow creating profile files"),
            FlagDecl("replace", "Replace an existing profile"),
            FlagDecl("yes", "Confirm the import", ParamEffect.Write)),
        Decl("recipe/recipe.play", "Preview or start a game", "recipe.play@1",
            Arg("id", "Pack id", completer: "recipe.pack-id"),
            FlagDecl("allow-launch", "Ask the store to start the game"),
            OptionDecl("args", "Arguments passed after the store app id")),
    ];

    private static CommandDeclaration Decl(
        string id,
        string summary,
        string payload,
        params ParamDeclaration[] parameters)
    {
        var position = 0;
        var normalized = parameters
            .Select(parameter => parameter.Kind == ParamKind.Argument
                ? parameter with { Position = position++ }
                : parameter)
            .ToArray();
        return new CommandDeclaration(
            new CommandId(id),
            summary,
            Stability.Stable,
            normalized,
            Description: summary,
            PayloadType: payload);
    }

    private static ParamDeclaration Arg(
        string name,
        string help,
        bool required = true,
        string? completer = null,
        string[]? dependencies = null) => new(
        name,
        ParamKind.Argument,
        WireType.String,
        required,
        Position: 0,
        LongName: null,
        ShortName: null,
        Help: help,
        CompleterTypeName: completer,
        Dependencies: dependencies,
        IdTypeName: null);

    private static ParamDeclaration FlagDecl(
        string name,
        string help,
        ParamEffect effect = ParamEffect.None) => new(
        name,
        ParamKind.Flag,
        WireType.Boolean,
        Required: false,
        Position: null,
        LongName: "--" + name,
        ShortName: null,
        Help: help,
        CompleterTypeName: null,
        Dependencies: null,
        IdTypeName: null,
        Effect: effect != ParamEffect.None
            ? effect
            : name switch
            {
                "allow-network" => ParamEffect.Network,
                "allow-write" => ParamEffect.Write,
                "allow-launch" => ParamEffect.Process,
                "adopt" => ParamEffect.Write,
                "force" => ParamEffect.Write,
                _ => ParamEffect.None,
            });

    private static ParamDeclaration OptionDecl(string name, string help) => new(
        name,
        ParamKind.Option,
        WireType.String,
        Required: false,
        Position: null,
        LongName: "--" + name,
        ShortName: null,
        Help: help,
        CompleterTypeName: null,
        Dependencies: null,
        IdTypeName: null);

    private static ParamDeclaration IntOptionDecl(string name, string help) => new(
        name,
        ParamKind.Option,
        WireType.Int32,
        Required: false,
        Position: null,
        LongName: "--" + name,
        ShortName: null,
        Help: help,
        CompleterTypeName: null,
        Dependencies: null,
        IdTypeName: null);
}

internal sealed record RecipeFeedGenerationView(
    IReadOnlyList<RecipeFeedGeneration> Generations)
    : RecipeCommandResult(
        true,
        FieldsOf(Generations),
        new RecipeFeedGenerationPayload(Generations))
{
    private static IReadOnlyList<ResultField> FieldsOf(
        IReadOnlyList<RecipeFeedGeneration> generations) =>
        generations.Count == 0
            ? [new ResultField("Generation", "No external pack feed is installed.")]
            :
            [
                .. generations.Select(generation => new ResultField(
                    generation.Id.Length == 0 ? "Error" : generation.Id,
                    generation.Id.Length == 0
                        ? generation.Error ?? "The generation could not be read."
                        : $"{generation.Packs} pack(s)"
                            + (generation.Active ? " — active" : string.Empty)
                            + (generation.Previous ? " — previous" : string.Empty)
                            + (generation.Error is null
                                ? string.Empty
                                : " — " + generation.Error))),
            ];
}

internal sealed record RecipeFeedCheckView(RecipeFeedCheck Check)
    : RecipeCommandResult(true, FieldsOf(Check), Check)
{
    private static IReadOnlyList<ResultField> FieldsOf(RecipeFeedCheck check) =>
    [
        new("Candidate", check.Candidate),
        new("CanApply", check.CanApply ? "yes" : "no"),
        .. check.Rows.Select(row => new ResultField(
            row.Action,
            $"{row.Id}: {row.Current ?? "—"} -> {row.Candidate ?? "—"}")),
        .. check.Warnings.Select(warning => new ResultField("Warning", warning)),
        .. check.Errors.Select(error => new ResultField("Error", error)),
    ];
}

internal sealed record RecipeFeedChangeView(RecipeFeedChange Change)
    : RecipeCommandResult(
        Change.Succeeded,
        FieldsOf(Change),
        Change,
        Change.Succeeded
            ? null
            : new ProductError(
                Change.Code ?? "recipe.feed-failed",
                Change.Detail))
{
    private static IReadOnlyList<ResultField> FieldsOf(RecipeFeedChange change) =>
    [
        new("Succeeded", change.Succeeded ? "yes" : "no"),
        new("Code", change.Code),
        new("Detail", change.Detail),
        new("Active", change.Active),
        new("Previous", change.Previous),
        new("RestartRequired", change.RestartRequired ? "yes" : "no"),
    ];
}

internal sealed record RecipeCatalogRow(
    string Id,
    string DisplayName,
    string Community,
    string Support,
    string? Reason,
    IReadOnlyDictionary<string, string> Stores,
    string? Loader,
    string? PackId);

internal sealed record RecipeCatalogView(
    IReadOnlyList<RecipeCatalogRow> Games,
    IReadOnlyList<string> Errors)
    : RecipeCommandResult(
        true,
        FieldsOf(Games, Errors),
        new RecipeCatalogPayload(Games, Errors))
{
    private static IReadOnlyList<ResultField> FieldsOf(
        IReadOnlyList<RecipeCatalogRow> games,
        IReadOnlyList<string> errors) =>
    [
        .. games.Select(game => new ResultField(
            "Game",
            $"{game.DisplayName} ({game.Id}) — {game.Support}"
                + (game.Reason is null ? string.Empty : $": {game.Reason}"))),
        .. errors.Select(error => new ResultField("Error", error)),
    ];
}

internal sealed record RecipePackRow(
    string Id,
    string DisplayName,
    string Version,
    string Family,
    string Launch,
    string Community,
    string Provenance);

internal sealed record RecipeValidationRow(string Id, string DisplayName, string Status);

internal sealed record RecipeValidationView(
    IReadOnlyList<RecipeValidationRow> Packs,
    IReadOnlyList<string> Errors,
    string Effects);

internal sealed record RecipeStatusRow(
    string Id,
    string DisplayName,
    string? StoreKind,
    string? StoreId,
    bool StoreFound,
    bool Installed,
    bool LoaderInstalled,
    string? LoaderVersion,
    string? ActiveProfile,
    int EnabledMods,
    bool Running,
    string Next);

internal sealed record RecipeStatusView(
    RecipeStatusRow Status,
    string Next,
    string LayoutRoot,
    string? StoreRoot,
    string? BuildId)
    : RecipeCommandResult(
        true,
        FieldsOf(Status, Next, LayoutRoot, StoreRoot, BuildId),
        new RecipeStatusPayload(Status, Next, LayoutRoot, StoreRoot, BuildId))
{
    private static IReadOnlyList<ResultField> FieldsOf(
        RecipeStatusRow status,
        string next,
        string layoutRoot,
        string? storeRoot,
        string? buildId) =>
    [
        new("Id", status.Id),
        new("DisplayName", status.DisplayName),
        new("StoreKind", status.StoreKind),
        new("StoreId", status.StoreId),
        new("Store", status.StoreFound ? "found" : "not found"),
        new("Installed", status.Installed ? "yes" : "no"),
        new("Loader", status.LoaderInstalled ? "installed" : "not installed"),
        new("LoaderVersion", status.LoaderVersion),
        new("Profile", status.ActiveProfile),
        new("EnabledMods", status.EnabledMods.ToString(System.Globalization.CultureInfo.InvariantCulture)),
        new("Running", status.Running ? "yes" : "no"),
        new("LayoutRoot", layoutRoot),
        new("StoreRoot", storeRoot),
        new("BuildId", buildId),
        new("Next", next),
    ];
}

internal sealed record RecipeActionView(
    bool Succeeded,
    bool Refused,
    string Detail,
    string? Version,
    IReadOnlyList<string> Warnings,
    string? Code = null)
    : RecipeCommandResult(
        Succeeded,
        FieldsOf(Succeeded, Refused, Detail, Version, Warnings, Code),
        new RecipeActionPayload(Succeeded, Refused, Detail, Version, Warnings, Code),
        Succeeded
            ? null
            : new ProductError(
                Code ?? "recipe.failed",
                string.IsNullOrWhiteSpace(Detail) ? "The recipe action failed." : Detail))
{
    private static IReadOnlyList<ResultField> FieldsOf(
        bool succeeded,
        bool refused,
        string detail,
        string? version,
        IReadOnlyList<string> warnings,
        string? code) =>
    [
        new("Succeeded", succeeded ? "yes" : "no"),
        new("Detail", detail),
        new("Code", code),
        new("Refused", refused ? "yes" : "no"),
        new("Version", version),
        .. warnings.Select(warning => new ResultField("Warning", warning)),
    ];
}

internal sealed record RecipeSearchView(
    IReadOnlyList<RecipeSearchRow> Packages)
    : RecipeCommandResult(
        true,
        FieldsOf(Packages),
        new RecipeSearchPayload(Packages))
{
    private static IReadOnlyList<ResultField> FieldsOf(
        IReadOnlyList<RecipeSearchRow> packages) =>
        packages.Count == 0
            ? [new ResultField("Package", "No package matched the search.")]
            :
            [
                .. packages.Select(package => new ResultField(
                    "Package",
                    $"{package.Namespace}/{package.Name} — "
                    + (package.Description ?? "no description")
                    + $" ({package.Downloads} downloads)"
                    + (package.Deprecated ? " [deprecated]" : string.Empty))),
            ];
}

internal sealed record RecipeOutdatedView(
    IReadOnlyList<RecipeOutdatedRow> Packages)
    : RecipeCommandResult(
        true,
        FieldsOf(Packages),
        new RecipeOutdatedPayload(Packages))
{
    private static IReadOnlyList<ResultField> FieldsOf(
        IReadOnlyList<RecipeOutdatedRow> packages) =>
        packages.Count == 0
            ? [new ResultField("Package", "Every installed package is up to date.")]
            :
            [
                .. packages.Select(package => new ResultField(
                    "Package",
                    $"{package.Namespace}/{package.Name}: {package.Installed} -> "
                    + $"{package.Latest}"
                    + (package.Enabled ? string.Empty : " [disabled]"))),
            ];
}

internal sealed record RecipeLoaderVerifyView(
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
    IReadOnlyList<string> Warnings)
    : RecipeCommandResult(
        Installed && Healthy,
        FieldsOf(
            Id, Installed, Healthy, Version, Integrity, FileCount, MissingFiles,
            TamperedFiles, ExtraFiles, Next, Code, Warnings),
        new RecipeLoaderVerifyPayload(
            Id, Installed, Healthy, Version, Integrity, FileCount, MissingFiles,
            TamperedFiles, ExtraFiles, Next, Code, Warnings),
        Installed && Healthy
            ? null
            : new ProductError(
                Code ?? "recipe.loader-verify-failed",
                Installed
                    ? "The installed loader is not healthy."
                    : "The loader is not installed."))
{
    private static IReadOnlyList<ResultField> FieldsOf(
        string id,
        bool installed,
        bool healthy,
        string? version,
        string integrity,
        int fileCount,
        IReadOnlyList<string> missingFiles,
        IReadOnlyList<string> tamperedFiles,
        IReadOnlyList<string> extraFiles,
        string next,
        string? code,
        IReadOnlyList<string> warnings) =>
    [
        new("Id", id),
        new("Installed", installed ? "yes" : "no"),
        new("Healthy", healthy ? "yes" : "no"),
        new("Code", code),
        new("Version", version),
        new("Integrity", integrity),
        new("FileCount", fileCount.ToString(System.Globalization.CultureInfo.InvariantCulture)),
        .. missingFiles.Select(file => new ResultField("Missing", file)),
        .. tamperedFiles.Select(file => new ResultField("Tampered", file)),
        .. extraFiles.Select(file => new ResultField("Extra", file)),
        new("Next", next),
        .. warnings.Select(warning => new ResultField("Warning", warning)),
    ];
}

internal sealed record RecipeModRow(
    string Namespace,
    string Name,
    string Version,
    bool Enabled,
    int Files,
    string ModType,
    string InstallRule,
    IReadOnlyList<string> InstallChoices);

internal sealed record RecipeOrderRow(
    int Index,
    string Key,
    string Version,
    string ModType,
    string InstallRule);

internal sealed record RecipeOrderView(
    string Pack,
    string? Profile,
    IReadOnlyList<RecipeOrderRow> Order)
    : RecipeCommandResult(
        true,
        FieldsOf(Order),
        new RecipeOrderPayload(Pack, Profile, Order))
{
    private static IReadOnlyList<ResultField> FieldsOf(
        IReadOnlyList<RecipeOrderRow> order) =>
        order.Count == 0
            ? [new ResultField("Order", "No enabled package has a load-order position.")]
            :
            [
                .. order.Select(row => new ResultField(
                    row.Index.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    $"{row.Key} {row.Version}"
                    + (string.IsNullOrWhiteSpace(row.ModType)
                        ? string.Empty
                        : $" [{row.ModType}]"))),
            ];
}

internal sealed record RecipePlanOption(string Id, string Label);

internal sealed record RecipePlanChoice(
    string Id,
    string Label,
    bool Multiple,
    IReadOnlyList<RecipePlanOption> Options);

internal sealed record RecipePlanPackage(
    string Key,
    string Version,
    string RuleId,
    string ModType,
    string Installer,
    string PlanHash,
    bool NeedsChoice,
    IReadOnlyList<RecipePlanChoice> Choices,
    IReadOnlyList<string> Files,
    IReadOnlyList<string> Warnings);

internal sealed record RecipePlanView(
    string Pack,
    IReadOnlyList<RecipePlanPackage> Packages,
    IReadOnlyList<string> Warnings)
    : RecipeCommandResult(
        true,
        FieldsOf(Packages, Warnings),
        new RecipePlanPayload(Pack, Packages, Warnings))
{
    public bool NeedsChoice => Packages.Any(package => package.NeedsChoice);

    private static IReadOnlyList<ResultField> FieldsOf(
        IReadOnlyList<RecipePlanPackage> packages,
        IReadOnlyList<string> warnings) =>
        packages.Count == 0
            ? [new ResultField("Plan", "No installable package was resolved.")]
            :
            [
                .. packages.Select(package => new ResultField(
                    "Package",
                    $"{package.Key} {package.Version} — {package.RuleId} "
                        + $"({package.Files.Count} file(s))"
                        + (package.NeedsChoice ? " — choices required" : string.Empty))),
                .. packages.Where(package => package.NeedsChoice)
                    .SelectMany(package => package.Choices)
                    .Select(choice => new ResultField(
                        "Choice",
                        $"{choice.Id} [{(choice.Multiple ? "multiple" : "one")}: "
                            + string.Join("|", choice.Options.Select(option => option.Id))
                            + $"] — {choice.Label}")),
                new ResultField(
                    "NeedsChoice",
                    packages.Any(package => package.NeedsChoice) ? "yes" : "no"),
                .. warnings.Select(warning => new ResultField("Warning", warning)),
            ];
}

internal sealed record RecipeModChangeView(
    bool Succeeded,
    int Changed,
    IReadOnlyList<string> Packages,
    IReadOnlyList<string> Warnings);

internal sealed record RecipeModRemoveView(
    bool Succeeded,
    IReadOnlyList<string> Removed,
    IReadOnlyList<string> DisabledDependents,
    IReadOnlyList<string> Kept,
    IReadOnlyList<string> Warnings);

internal sealed record RecipeProfileRow(
    string Name,
    bool Active,
    int Packages,
    int Enabled);

internal sealed record RecipeProfileResultView(bool Succeeded, string Name, bool Active);

internal sealed record RecipePlayView : RecipeCommandResult
{
    public RecipePlayView(
        bool started,
        string mode,
        string command,
        string? error,
        string next,
        string? warning)
        : base(
            started || string.Equals(mode, "preview", StringComparison.Ordinal),
            FieldsOf(started, mode, command, error, next, warning),
            new RecipePlayPayload(started, mode, command, error, next, warning),
            started || string.Equals(mode, "preview", StringComparison.Ordinal)
                ? null
                : new ProductError(
                    "recipe.play-failed",
                    error ?? "The game did not start.",
                    next))
    {
        Started = started;
        Mode = mode;
        Command = command;
        Error = error;
        Next = next;
        Warning = warning;
    }

    public bool Started { get; init; }

    public string Mode { get; init; }

    public string Command { get; init; }

    /// <summary>The plain-text launch error; the typed failure is carried in the inherited
    /// <see cref="ProductCommandResult.Error"/> property.</summary>
    public new string? Error { get; init; }

    public string Next { get; init; }

    public string? Warning { get; init; }

    private static IReadOnlyList<ResultField> FieldsOf(
        bool started,
        string mode,
        string command,
        string? error,
        string next,
        string? warning) =>
    [
        new("Started", started ? "yes" : "no"),
        new("Mode", mode),
        new("Command", command),
        new("Error", error),
        new("Warning", warning),
        new("Next", next),
    ];
}

/// <summary>A refused or failed command result that still renders its own fields and gives the
/// process a non-zero outcome.</summary>
internal sealed record RecipeActionResult : RecipeCommandResult
{
    public RecipeActionResult(
        bool succeeded,
        string error,
        IReadOnlyList<string> warnings,
        string? code = null,
        string? next = null)
        : base(
            succeeded,
            FieldsOf(error, warnings, code, next),
            new RecipeResultPayload(succeeded, error, warnings, code, next),
            succeeded
                ? null
                : FailureError(code, error, next))
    {
        Error = error;
        Warnings = warnings;
        Code = code;
        Next = next;
    }

    /// <summary>The plain-text refusal; the typed failure is carried in the inherited
    /// <see cref="ProductCommandResult.Error"/> property.</summary>
    public new string Error { get; init; }

    public IReadOnlyList<string> Warnings { get; init; }

    public string? Code { get; init; }

    public string? Next { get; init; }

    public static RecipeActionResult Failed(string error, string? code = null) =>
        new(false, error, [], code);

    private static IReadOnlyList<ResultField> FieldsOf(
        string error,
        IReadOnlyList<string> warnings,
        string? code,
        string? next) =>
    [
        new("Error", error),
        new("Code", code),
        .. (next is null
            ? Array.Empty<ResultField>()
            : new[] { new ResultField("Next", next) }),
        .. warnings.Select(warning => new ResultField("Warning", warning)),
    ];
}

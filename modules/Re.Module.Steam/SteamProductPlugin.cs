using System.Globalization;
using Re.GameKit;
using Re.Abi;
using Re.Module.Sdk;
using Re.Product;
using Re.Steam;
using Re.Vocab.Core;

namespace Re.Module.Steam;

/// <summary>Registers the generic Steam library and launch surface. It is an extension module, not
/// a game: no game name or ecosystem id enters the base launcher.</summary>
internal sealed class SteamProductPlugin(SteamCatalog catalog) : IPlugin
{
    internal static readonly PluginId Id = new("re.product.steam");

    public void Configure(IPluginBuilder builder)
    {
        PayloadMetadata.Register(SteamJsonContext.Default);
        builder.Contribute(
            VocabularyPoints.SubjectKinds,
            new SubjectKindDeclaration(
                SteamDirectLaunch.Kind,
                [Aspects.Launchable],
                "Steam app launch"));
        builder.Export<ISteamOperations>(_ => new SteamOperations(catalog));
        builder.Export<ILaunchable>(_ => new SteamDirectLaunch(catalog));
        builder.Export<IStorageBoundaryProvider>(_ => new SteamLaunchStorage(catalog));
        builder.AddSteamCommands();
    }

    public Task ActivateAsync(IActivationContext context, CancellationToken ct) =>
        Task.CompletedTask;

    public Task DeactivateAsync(CancellationToken ct) => Task.CompletedTask;
}

/// <summary>Turns local Steam facts and Steam requests into the shared product result shape.</summary>
internal sealed class SteamOperations(SteamCatalog catalog) : ISteamOperations
{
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
                ("steam.list", SteamListInput value) => List(value),
                ("steam.status", SteamStatusInput value) => Status(value),
                ("steam.workshop", SteamWorkshopInput value) => Workshop(value, ct),
                ("steam.workshop.download", SteamWorkshopDownloadInput value) =>
                    await DownloadWorkshopAsync(value, ct).ConfigureAwait(false),
                ("steam.install", SteamInstallInput value) => await InstallAsync(value, ct),
                ("steam.play", SteamPlayInput value) => await PlayAsync(value, ct),
                ("steam.doctor", SteamDoctorInput) => Doctor(),
                _ => ProductCommandResult.Failure(
                    $"Steam operation '{operation}' is not available in this build."),
            };
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return ProductCommandResult.Failure(exception.Message);
        }
    }

    private ProductCommandResult List(SteamListInput input)
    {
        var apps = input.All ? catalog.AllApps : catalog.Games;
        var fields = apps
            .Select(app => new ResultField(
                $"{app.Name} ({app.AppId})",
                $"{app.InstallState}; {app.InstallDirectory}"))
            .ToList();
        if (fields.Count == 0)
            fields.Add(new ResultField(
                "Games",
                input.All
                    ? "No Steam app manifests were found."
                    : "No installed Steam games were found."));

        var rows = apps
            .Select(app => new[]
            {
                ProductPresentation.Cell(
                    app.AppId.ToString(CultureInfo.InvariantCulture), Emphasis.Muted),
                ProductPresentation.Cell(app.Name),
                ProductPresentation.Cell(app.InstallState, InstallTone(app.InstallState)),
                ProductPresentation.Cell(TransferText(app.Transfer), TransferTone(app)),
                ProductPresentation.Cell(app.BuildId ?? "—", Emphasis.Muted),
            })
            .ToArray();
        var view = ProductPresentation.Table(
            input.All ? "Steam apps" : "Steam games",
            ["Id", "Game", "State", "Progress", "Build"], rows);
        var payload = apps.Select(SteamAppView.From).ToArray();
        return new RichProductResult(true, fields, view, payload);
    }

    private ProductCommandResult Status(SteamStatusInput input)
    {
        var resolution = catalog.Resolve(input.App);
        if (!resolution.Resolved)
            return ProductCommandResult.Refusal(resolution.ErrorCode!, resolution.Error!);

        var status = catalog.Status(resolution.AppId, resolution.App);
        var fields = StatusFields(status);
        return new FetchProductResult(true, fields, StatusView(status), status);
    }

    private ProductCommandResult Workshop(SteamWorkshopInput input, CancellationToken ct)
    {
        var resolution = catalog.Resolve(input.App);
        if (!resolution.Resolved)
            return ProductCommandResult.Refusal(resolution.ErrorCode!, resolution.Error!);

        var state = catalog.WorkshopState(resolution.AppId);
        var integrity = new Dictionary<ulong, SteamWorkshopIntegrity>();
        if (input.Verify)
        {
            foreach (var item in state.Items)
                integrity[item.ItemId] = catalog.WorkshopIntegrity(
                    resolution.AppId, item.ItemId, ct);
        }

        var appName = resolution.App?.Name
            ?? $"App {resolution.AppId.ToString(CultureInfo.InvariantCulture)}";
        var rows = state.Items
            .Select(item =>
            {
                integrity.TryGetValue(item.ItemId, out var measured);
                return new[]
                {
                    ProductPresentation.Cell(
                        item.ItemId.ToString(CultureInfo.InvariantCulture), Emphasis.Muted),
                    ProductPresentation.Cell(ByteSize(item.Size), Emphasis.Neutral),
                    ProductPresentation.Cell(
                        measured?.ActualBytes is { } actual ? ByteSize(actual) : "—",
                        Emphasis.Muted),
                    ProductPresentation.Cell(
                        input.Verify
                            ? measured?.State ?? SteamWorkshopIntegrityState.Unknown
                            : "unchecked",
                        input.Verify ? IntegrityTone(measured) : Emphasis.Muted),
                    ProductPresentation.Cell(
                        WorkshopTime(item.TimeUpdated)?.ToString(
                            "u", CultureInfo.InvariantCulture) ?? "—",
                        Emphasis.Muted),
                };
            })
            .ToArray();
        var fields = new List<ResultField>
        {
            new("App", appName),
            new("App id", resolution.AppId.ToString(CultureInfo.InvariantCulture)),
            new("Workshop items", state.Items.Count.ToString(CultureInfo.InvariantCulture)),
            new("Verification", input.Verify
                ? "measured each recorded item directory"
                : "manifest only; pass --verify to measure"),
        };
        if (input.Verify)
        {
            var refresh = integrity.Values.Count(item => item.NeedsRefresh);
            var extra = integrity.Values.Count(item =>
                item.State == SteamWorkshopIntegrityState.Extra);
            var unknown = integrity.Values.Count(item =>
                item.State == SteamWorkshopIntegrityState.Unknown);
            fields.Add(new ResultField(
                "Integrity",
                $"{refresh} need refresh, {extra} extra, {unknown} unknown"));
        }

        var view = ProductPresentation.Table(
            input.Verify
                ? $"Steam Workshop · {appName} · verified"
                : $"Steam Workshop · {appName}",
            ["Id", "Size", "Actual", "State", "Updated"],
            rows);
        var payload = new SteamWorkshopView(
            resolution.AppId,
            input.Verify,
            state.Items
                .Select(item =>
                {
                    integrity.TryGetValue(item.ItemId, out var measured);
                    return new SteamWorkshopItemView(
                        item.ItemId,
                        item.Size,
                        WorkshopTime(item.TimeUpdated),
                        measured?.Path ?? catalog.WorkshopItem(
                            resolution.AppId, item.ItemId),
                        measured?.State,
                        measured?.ActualBytes,
                        measured?.Detail);
                })
                .ToArray());
        return new RichProductResult(true, fields, view, payload);
    }

    private async Task<ProductCommandResult> DownloadWorkshopAsync(
        SteamWorkshopDownloadInput input,
        CancellationToken ct)
    {
        var resolution = catalog.Resolve(input.App);
        if (!resolution.Resolved)
            return ProductCommandResult.Refusal(resolution.ErrorCode!, resolution.Error!);

        var ids = ParseWorkshopIds(input.Items);
        if (ids.Count == 0)
        {
            return ProductCommandResult.Refusal(
                "steam.workshop-item-required",
                "Give at least one Workshop item id, for example: "
                + "rl steam workshop download 294100 123456789 --allow-launch");
        }
        if (ids.Count > 64)
        {
            return ProductCommandResult.Refusal(
                "steam.workshop-item-limit",
                "A download request carries at most 64 Workshop item ids.");
        }

        var appName = resolution.App?.Name
            ?? $"App {resolution.AppId.ToString(CultureInfo.InvariantCulture)}";
        if (!input.AllowLaunch)
        {
            var preview = new SteamWorkshopDownloadView(
                resolution.AppId,
                Requested: false,
                Verified: input.Verify,
                ids.Select(id => new SteamWorkshopDownloadItemView(
                    id, null, Settled: false, AlreadyPresent: false, null, null, null, null))
                    .ToArray());
            var previewFields = new List<ResultField>
            {
                new("App", appName),
                new("App id", resolution.AppId.ToString(CultureInfo.InvariantCulture)),
                new("Workshop items", string.Join(
                    ", ", ids.Select(id => id.ToString(CultureInfo.InvariantCulture)))),
                new("Preview", "Re-run with --allow-launch to ask Steam to download the items."),
                new("Next", $"rl steam workshop download "
                    + $"{resolution.AppId.ToString(CultureInfo.InvariantCulture)} "
                    + $"{string.Join(",", ids)} --allow-launch"),
            };
            return new RichProductResult(
                true,
                previewFields,
                ProductPresentation.Panel("Workshop download preview", previewFields),
                preview);
        }

        if (catalog.ClientAvailable is false)
        {
            return ProductCommandResult.Refusal(
                "steam.steam-missing",
                "The Steam client executable was not found. Install Steam, then run: rl steam list");
        }

        var timeout = TimeSpan.FromSeconds(Math.Clamp(input.TimeoutSeconds, 5, 3600));
        SteamWorkshopDownloadView result;
        try
        {
            result = await catalog.DownloadWorkshopAsync(
                resolution.AppId, ids, input.Force, input.Verify, timeout, ct)
                .ConfigureAwait(false);
        }
        catch (TimeoutException exception)
        {
            return ProductCommandResult.Failed(new ProductError(
                "steam.workshop-timeout", exception.Message));
        }

        var skipped = result.Items.Count(item => item.AlreadyPresent);
        var missing = result.Items.Count(item => item.Path is null);
        var fields = new List<ResultField>
        {
            new("App", appName),
            new("App id", resolution.AppId.ToString(CultureInfo.InvariantCulture)),
            new("Workshop items", result.Items.Count.ToString(CultureInfo.InvariantCulture)),
            new("Requested", result.Requested ? "yes" : "no; content already present"),
            new("Already present", skipped.ToString(CultureInfo.InvariantCulture)),
        };
        if (result.Verified)
        {
            fields.Add(new ResultField(
                "Integrity",
                $"{result.Items.Count(item => item.Integrity ==
                    SteamWorkshopIntegrityState.Complete)} complete, "
                + $"{result.Items.Count(item => item.Integrity is
                    SteamWorkshopIntegrityState.Incomplete or
                    SteamWorkshopIntegrityState.Missing)} need refresh"));
        }
        fields.Add(new ResultField(
            "Caveat",
            "Steam's client command is undocumented; this is not a subscription and the item "
            + "will not auto-update."));
        fields.Add(new ResultField(
            "Next",
            $"rl steam workshop {resolution.AppId.ToString(CultureInfo.InvariantCulture)} --verify"));

        var rows = result.Items
            .Select(item => new[]
            {
                ProductPresentation.Cell(
                    item.ItemId.ToString(CultureInfo.InvariantCulture), Emphasis.Muted),
                ProductPresentation.Cell(
                    item.Path is null ? "missing" : DisplayText.Home(item.Path),
                    item.Path is null ? Emphasis.Negative : Emphasis.Neutral),
                ProductPresentation.Cell(
                    item.RecordedBytes is { } recorded ? ByteSize(recorded) : "—",
                    Emphasis.Muted),
                ProductPresentation.Cell(
                    item.ActualBytes is { } actual ? ByteSize(actual) : "—",
                    Emphasis.Muted),
                ProductPresentation.Cell(
                    item.Integrity ?? (item.Settled ? "settled" : "unchecked"),
                    item.Integrity switch
                    {
                        SteamWorkshopIntegrityState.Complete => Emphasis.Positive,
                        SteamWorkshopIntegrityState.Missing => Emphasis.Negative,
                        SteamWorkshopIntegrityState.Incomplete
                            or SteamWorkshopIntegrityState.Extra => Emphasis.Warning,
                        _ => Emphasis.Muted,
                    }),
            })
            .ToArray();
        var view = ProductPresentation.Table(
            $"Steam Workshop download · {appName}",
            ["Id", "Path", "Size", "Actual", "State"],
            rows);
        var response = new RichProductResult(
            missing == 0,
            fields,
            view,
            result);
        return missing == 0
            ? response
            : response with
            {
                Error = new ProductError(
                    "steam.workshop-download-incomplete",
                    $"{missing} Workshop item(s) were not found on disk after the download settled."),
            };
    }

    private static IReadOnlyList<ulong> ParseWorkshopIds(string text)
    {
        var ids = new List<ulong>();
        foreach (var part in text.Split(
            [',', ';', ' '],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!ulong.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var id)
                || id == 0)
            {
                return [];
            }
            if (!ids.Contains(id))
                ids.Add(id);
        }
        return ids;
    }

    private static DateTimeOffset? WorkshopTime(long seconds)
    {
        if (seconds <= 0)
            return null;
        try
        {
            return DateTimeOffset.FromUnixTimeSeconds(seconds);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private static Emphasis IntegrityTone(SteamWorkshopIntegrity? integrity) =>
        integrity?.State switch
        {
            SteamWorkshopIntegrityState.Complete => Emphasis.Positive,
            SteamWorkshopIntegrityState.Missing => Emphasis.Negative,
            SteamWorkshopIntegrityState.Incomplete or SteamWorkshopIntegrityState.Extra =>
                Emphasis.Warning,
            _ => Emphasis.Muted,
        };

    private async Task<ProductCommandResult> InstallAsync(
        SteamInstallInput input,
        CancellationToken ct)
    {
        var resolution = catalog.Resolve(input.App);
        if (!resolution.Resolved)
            return ProductCommandResult.Refusal(resolution.ErrorCode!, resolution.Error!);

        var result = await catalog.InstallAsync(
            resolution.AppId, input.AllowLaunch, ct).ConfigureAwait(false);
        var fields = ActionFields(result);
        if (result.AlreadyInstalled)
        {
            var working = result.InstallState is SteamInstallState.Installing or SteamInstallState.Queued;
            fields.Add(new ResultField(
                "Installed",
                working
                    ? "Steam is already working on this app."
                    : "yes; Steam owns the install and updates."));
            fields.Add(new ResultField(
                "Next", result.NextCommand ?? $"rl steam status {result.AppId}"));
            return new RichProductResult(
                true, fields, ProductPresentation.Panel(
                    working ? "Steam is already working on this game" : "Steam game already installed",
                    fields),
                result);
        }
        if (result.Preview)
        {
            fields.Add(new ResultField(
                "Consent", "Re-run with --allow-launch to open Steam's install flow."));
            fields.Add(new ResultField("Next", result.NextCommand!));
            return new RichProductResult(
                true, fields, ProductPresentation.Panel("Steam install preview", fields), result);
        }
        if (!result.Accepted)
        {
            fields.Add(new ResultField(
                "Next", result.NextCommand ?? $"rl steam status {result.AppId}"));
            return new RichProductResult(
                false, fields, ProductPresentation.Panel("Steam install refused", fields), result)
            {
                Error = new ProductError(
                    result.ErrorCode ?? "steam.install-refused",
                    result.Error ?? "Steam did not accept the install request."),
            };
        }
        fields.Add(new ResultField(
            result.Action == "validate" ? "Repair" : "Download",
            result.Action == "validate"
                ? "Steam owns file verification and any re-download."
                : "Steam owns the download and its queue."));
        fields.Add(new ResultField("Next", result.NextCommand ?? $"rl steam status {result.AppId}"));
        return new RichProductResult(
            true, fields, ProductPresentation.Panel(
                result.Action == "validate" ? "Steam verification requested" : "Steam install requested",
                fields),
            result);
    }

    private async Task<ProductCommandResult> PlayAsync(
        SteamPlayInput input,
        CancellationToken ct)
    {
        var resolution = catalog.Resolve(input.App);
        if (!resolution.Resolved)
            return ProductCommandResult.Refusal(resolution.ErrorCode!, resolution.Error!);

        var arguments = SteamCommandLine.Split(input.Args);
        var result = await catalog.PlayAsync(
            resolution.AppId, input.AllowLaunch, arguments, ct).ConfigureAwait(false);
        var fields = ActionFields(result);
        if (result.Preview)
        {
            fields.Add(new ResultField(
                "Consent", "Re-run with --allow-launch to ask Steam to start the game."));
            fields.Add(new ResultField("Next", result.NextCommand!));
            return new RichProductResult(
                true, fields, ProductPresentation.Panel("Steam launch preview", fields), result);
        }
        if (!result.Accepted)
        {
            if (result.NextCommand is not null)
                fields.Add(new ResultField("Next", result.NextCommand));
            return new RichProductResult(
                false, fields, ProductPresentation.Panel("Steam launch refused", fields), result)
            {
                Error = new ProductError(
                    result.ErrorCode ?? "steam.play-refused",
                    result.Error ?? "Steam did not accept the launch request."),
            };
        }
        fields.Add(new ResultField("Process", "Steam owns the game process and its exit."));
        fields.Add(new ResultField(
            "Caveat", "Steam applies updates and this command returns when Steam accepts the "
            + "launch, not when a game or server finishes loading."));
        return new RichProductResult(
            true, fields, ProductPresentation.Panel("Steam Play", fields), result);
    }

    private ProductCommandResult Doctor()
    {
        var fields = new List<ResultField>
        {
            new("Steam root", catalog.Root is { Length: > 0 } root ? DisplayText.Home(root) : "not found"),
            new("Discovery", catalog.Discovery.Detail),
            new("Libraries", catalog.Discovery.Libraries.Count == 0
                ? "none"
                : string.Join(", ", catalog.Discovery.Libraries.Select(DisplayText.Home))),
            new("Searched", catalog.Discovery.Searched.Count.ToString(CultureInfo.InvariantCulture)),
            new("Client", ClientText(catalog.ClientState)),
            new("Account", AccountText(catalog.Session)),
            new("Manifests", catalog.AllApps.Count.ToString(CultureInfo.InvariantCulture)),
            new("Games", catalog.Games.Count.ToString(CultureInfo.InvariantCulture)),
        };
        foreach (var issue in catalog.ManifestIssues)
            fields.Add(new ResultField("Manifest issue", $"{issue.AppId}: {issue.Detail}"));
        return new RichProductResult(
            true, fields, ProductPresentation.Panel("Steam discovery", fields),
            new SteamDoctorView(
                catalog.Discovery,
                catalog.ClientState,
                catalog.Session,
                catalog.AllApps.Count,
                catalog.Games.Count,
                catalog.ManifestIssues));
    }

    private static string DlcText(SteamAppStatus status)
    {
        var ids = status.DlcAppIds;
        return ids.Count == 0
            ? "none recorded"
            : string.Join(", ", ids.Select(id => id.ToString(CultureInfo.InvariantCulture)));
    }

    private static string DepotsText(SteamAppStatus status) =>
        $"{status.InstalledDepots.Count.ToString(CultureInfo.InvariantCulture)} installed, "
        + $"{status.SharedDepots.Count.ToString(CultureInfo.InvariantCulture)} shared";

    private static List<ResultField> StatusFields(SteamAppStatus status)
    {
        var fields = new List<ResultField>
        {
            new("App", status.AppName ?? $"App {status.AppId}"),
            new("App id", status.AppId.ToString(CultureInfo.InvariantCulture)),
            new("Installed", status.Installed ? "yes" : "no"),
            new("Install state", status.InstallState),
            new("Install dir", DisplayText.Home(status.InstallDirectory) ?? "—"),
            new("Library", DisplayText.Home(status.LibraryRoot) ?? "—"),
            new("Build", status.BuildId ?? "—"),
            new("Target build", status.TargetBuildId ?? "—"),
            new("Size on disk", status.SizeOnDisk is { } size ? ByteSize(size) : "—"),
            new("DLC apps", DlcText(status)),
            new("Depots", DepotsText(status)),
            new("Transfer", TransferText(status.Transfer)),
            new("Updated", status.UpdatedAt?.ToString("u", CultureInfo.InvariantCulture) ?? "—"),
            new("Steam", status.SteamFound ? DisplayText.Home(status.SteamRoot) ?? "found" : "not found"),
            new("Steam client", status.Client.Detail),
            new("Steam account", status.Session.Detail),
            new("Ownership", status.Ownership.Detail),
            new("Compatibility tool", Tool(status.Launch)),
            new("Launch options", status.Launch.LaunchOptions is { Length: > 0 } options
                ? options
                : "default"),
            new("Prefix", status.PrefixVersion is { Length: > 0 } version
                ? version
                : status.PrefixExists ? "created" : "not created"),
            new("Artwork", status.Artwork is { } artwork
                ? $"{artwork.Kind}: {DisplayText.Home(artwork.Path)}"
                : "none cached"),
            new("Next", status.Next),
        };
        fields.AddRange(status.ManifestIssues.Select(issue => new ResultField(
            "Manifest issue", $"{issue.AppId}: {issue.Detail}")));
        return fields;
    }

    private FetchView StatusView(SteamAppStatus status)
    {
        var name = status.AppName ?? $"App {status.AppId}";
        var dlc = DlcText(status);
        var sections = new List<FetchSection>
        {
            new(
                "Steam",
                [
                    ProductPresentation.Fact(
                        FetchIcon.Store,
                        "Root",
                        status.SteamFound ? DisplayText.Home(status.SteamRoot) ?? "found" : "not found",
                        status.SteamFound ? Emphasis.Neutral : Emphasis.Negative),
                    ProductPresentation.Fact(
                        FetchIcon.State,
                        "Client",
                        ClientText(status.Client),
                        status.Client.Running ? Emphasis.Positive : Emphasis.Muted),
                    ProductPresentation.Fact(
                        FetchIcon.Key,
                        "Account",
                        AccountText(status.Session),
                        status.Session.Known ? Emphasis.Neutral : Emphasis.Muted),
                ]),
            new(
                "App",
                [
                    ProductPresentation.Fact(
                        FetchIcon.Package, "Game", $"{name} ({status.AppId})"),
                    ProductPresentation.Fact(
                        FetchIcon.Data, "Install state", status.InstallState,
                        InstallTone(status.InstallState)),
                    ProductPresentation.Fact(
                        FetchIcon.Path, "Game dir", DisplayText.Home(status.InstallDirectory) ?? "—"),
                    ProductPresentation.Fact(
                        FetchIcon.Version, "Build", status.BuildId ?? "—",
                        status.BuildId is null ? Emphasis.Muted : Emphasis.Neutral),
                    ProductPresentation.Fact(
                        FetchIcon.Target,
                        "Target build",
                        status.TargetBuildId ?? "—",
                        status.TargetBuildId is null ? Emphasis.Muted : Emphasis.Warning),
                    ProductPresentation.Fact(
                        FetchIcon.Data,
                        "Transfer",
                        TransferText(status.Transfer),
                        TransferTone(status.Transfer)),
                    ProductPresentation.Fact(
                        FetchIcon.Data,
                        "Size on disk",
                        status.SizeOnDisk is { } size ? ByteSize(size) : "—",
                        status.SizeOnDisk is null ? Emphasis.Muted : Emphasis.Neutral),
                    ProductPresentation.Fact(
                        FetchIcon.Clock,
                        "Updated",
                        status.UpdatedAt?.ToString("u", CultureInfo.InvariantCulture) ?? "—",
                        status.UpdatedAt is null ? Emphasis.Muted : Emphasis.Neutral),
                ]),
            new(
                "Content",
                [
                    ProductPresentation.Fact(
                        FetchIcon.Package,
                        "DLC apps",
                        dlc,
                        dlc == "none recorded" ? Emphasis.Muted : Emphasis.Neutral),
                    ProductPresentation.Fact(
                        FetchIcon.Data,
                        "Installed depots",
                        status.InstalledDepots.Count.ToString(CultureInfo.InvariantCulture),
                        status.InstalledDepots.Count == 0 ? Emphasis.Muted : Emphasis.Neutral),
                    ProductPresentation.Fact(
                        FetchIcon.Data,
                        "Shared depots",
                        status.SharedDepots.Count.ToString(CultureInfo.InvariantCulture),
                        status.SharedDepots.Count == 0 ? Emphasis.Muted : Emphasis.Neutral),
                ]),
            new(
                "Launch",
                [
                    ProductPresentation.Fact(
                        FetchIcon.Target,
                        "Compatibility",
                        Tool(status.Launch),
                        ToolTone(status.Launch)),
                    ProductPresentation.Fact(
                        FetchIcon.Info,
                        "Options",
                        status.Launch.LaunchOptions is { Length: > 0 } options
                            ? options
                            : "default"),
                    ProductPresentation.Fact(
                        FetchIcon.Data,
                        "Prefix",
                        status.PrefixVersion is { Length: > 0 } version
                            ? version
                            : status.PrefixExists ? "created" : "not created",
                        status.PrefixExists ? Emphasis.Neutral : Emphasis.Muted),
                ]),
        };
        return ProductPresentation.Fetch(
            $"{name} @ Steam",
            new FetchEmblem(name, $"steam:{status.AppId}"),
            sections,
            status.Next,
            ImageArt.FromFile(status.Artwork?.Path));
    }

    private static List<ResultField> ActionFields(SteamActionResult result)
    {
        var fields = new List<ResultField> { new("Action", result.Action) };
        if (result.LaunchOutcome is { } outcome)
            fields.Add(new ResultField("Launch outcome", OutcomeLabel(outcome)));
        if (result.Preview)
            fields.Add(new ResultField("Launch", "preview"));
        else if (result.Accepted && !result.AlreadyInstalled && result.LaunchOutcome is null)
            fields.Add(new ResultField("Steam", "request accepted"));
        if (result.Warning is not null)
            fields.Add(new ResultField("Warning", result.Warning));
        if (result.Error is not null)
            fields.Add(new ResultField("Error", result.Error));
        if (result.ErrorCode is not null)
            fields.Add(new ResultField("Error code", result.ErrorCode));
        if (result.Steam is { } steam)
        {
            if (!string.IsNullOrWhiteSpace(steam.Error))
                fields.Add(new ResultField("Steam error", steam.Error));
            if (!string.IsNullOrWhiteSpace(steam.Output))
                fields.Add(new ResultField("Steam output", steam.Output.Trim()));
        }
        return fields;
    }

    private static string OutcomeLabel(string outcome) => outcome switch
    {
        SteamActionOutcome.ExternalHandoff =>
            "handed to Steam; Steam owns the game process and its exit",
        SteamActionOutcome.Refused => "refused; no game process was handed to Steam",
        _ => outcome,
    };

    private static string ClientText(SteamClientState client) =>
        client.Running
            ? client.Pid is int pid ? $"running (pid {pid})" : "running"
            : client.Pid is int stale
                ? $"stale (pid {stale})"
                : "not running";

    private static string AccountText(SteamSessionState session)
    {
        var name = session.PersonaName is { Length: > 0 } persona
            ? persona
            : session.AccountName;
        if (!session.Known)
            return "no remembered login";
        return name is { Length: > 0 }
            ? $"{name} · ownership unverified"
            : "remembered login · identity not read";
    }

    private static string Tool(SteamLaunchConfiguration launch)
    {
        if (string.IsNullOrWhiteSpace(launch.CompatTool))
            return "no compatibility mapping";
        var scope = launch.CompatToolIsGlobal ? " · global default" : string.Empty;
        return launch.CompatToolInstalled == false
            ? $"{launch.CompatTool}{scope} (not installed)"
            : launch.CompatToolVersion is { Length: > 0 } version
                ? $"{launch.CompatTool}{scope} ({version})"
                : $"{launch.CompatTool}{scope}";
    }

    private static Emphasis ToolTone(SteamLaunchConfiguration launch) =>
        string.IsNullOrWhiteSpace(launch.CompatTool)
            ? Emphasis.Muted
            : launch.CompatToolInstalled == false
                ? Emphasis.Negative
                : Emphasis.Positive;

    private static Emphasis InstallTone(string state) => state switch
    {
        SteamInstallState.Installed => Emphasis.Positive,
        SteamInstallState.Installing or SteamInstallState.Queued => Emphasis.Warning,
        SteamInstallState.FilesCorrupt => Emphasis.Negative,
        SteamInstallState.Unavailable or SteamInstallState.NotInstalled => Emphasis.Muted,
        _ => Emphasis.Neutral,
    };

    private static string TransferText(SteamTransferProgress? transfer)
    {
        if (transfer is not { IsActive: true } || transfer.Percent is not { } percent)
            return "—";
        return $"{percent}% · {ByteSize(transfer.CompletedBytes)} / {ByteSize(transfer.TotalBytes)}";
    }

    private static Emphasis TransferTone(SteamApp app) =>
        app.Transfer is { IsActive: true } ? Emphasis.Warning : Emphasis.Muted;

    private static Emphasis TransferTone(SteamTransferProgress? transfer) =>
        transfer is { IsActive: true } ? Emphasis.Warning : Emphasis.Muted;

    private static string ByteSize(long bytes)
    {
        if (bytes < 1024)
            return $"{bytes} B";
        string[] units = ["KiB", "MiB", "GiB", "TiB"];
        var value = (double)bytes;
        var unit = -1;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return $"{value:0.#} {units[unit]}";
    }
}

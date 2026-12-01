using System.Globalization;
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
        builder.Export<ISteamOperations>(_ => new SteamOperations(catalog));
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
                ProductPresentation.Cell(app.BuildId ?? "—", Emphasis.Muted),
            })
            .ToArray();
        var view = ProductPresentation.Table(
            input.All ? "Steam apps" : "Steam games",
            ["Id", "Game", "State", "Build"], rows);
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
                false, fields, ProductPresentation.Panel("Steam install refused", fields), result);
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
                false, fields, ProductPresentation.Panel("Steam launch refused", fields), result);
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
            new("Steam root", catalog.Root is { Length: > 0 } root ? HomePath(root) : "not found"),
            new("Discovery", catalog.Discovery.Detail),
            new("Libraries", catalog.Discovery.Libraries.Count == 0
                ? "none"
                : string.Join(", ", catalog.Discovery.Libraries.Select(HomePath))),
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

    private static List<ResultField> StatusFields(SteamAppStatus status)
    {
        var fields = new List<ResultField>
        {
            new("App", status.AppName ?? $"App {status.AppId}"),
            new("App id", status.AppId.ToString(CultureInfo.InvariantCulture)),
            new("Installed", status.Installed ? "yes" : "no"),
            new("Install state", status.InstallState),
            new("Install dir", HomePath(status.InstallDirectory) ?? "—"),
            new("Library", HomePath(status.LibraryRoot) ?? "—"),
            new("Build", status.BuildId ?? "—"),
            new("Updated", status.UpdatedAt?.ToString("u", CultureInfo.InvariantCulture) ?? "—"),
            new("Steam", status.SteamFound ? HomePath(status.SteamRoot) ?? "found" : "not found"),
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
                ? $"{artwork.Kind}: {HomePath(artwork.Path)}"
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
        var sections = new List<FetchSection>
        {
            new(
                "Steam",
                [
                    ProductPresentation.Fact(
                        FetchIcon.Steam,
                        "Root",
                        status.SteamFound ? HomePath(status.SteamRoot) ?? "found" : "not found",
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
                        FetchIcon.Path, "Game dir", HomePath(status.InstallDirectory) ?? "—"),
                    ProductPresentation.Fact(
                        FetchIcon.Version, "Build", status.BuildId ?? "—",
                        status.BuildId is null ? Emphasis.Muted : Emphasis.Neutral),
                    ProductPresentation.Fact(
                        FetchIcon.Clock,
                        "Updated",
                        status.UpdatedAt?.ToString("u", CultureInfo.InvariantCulture) ?? "—",
                        status.UpdatedAt is null ? Emphasis.Muted : Emphasis.Neutral),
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
        return session.Known && name is { Length: > 0 }
            ? $"{name} · ownership unverified"
            : "no remembered login";
    }

    private static string Tool(SteamLaunchConfiguration launch) =>
        string.IsNullOrWhiteSpace(launch.CompatTool)
            ? "no per-app mapping"
            : launch.CompatToolInstalled == false
                ? $"{launch.CompatTool} (not installed)"
                : launch.CompatToolVersion is { Length: > 0 } version
                    ? $"{launch.CompatTool} ({version})"
                    : launch.CompatTool;

    private static Emphasis ToolTone(SteamLaunchConfiguration launch) =>
        string.IsNullOrWhiteSpace(launch.CompatTool)
            ? Emphasis.Muted
            : launch.CompatToolInstalled == false
                ? Emphasis.Negative
                : Emphasis.Positive;

    private static string? HomePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return path;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(home))
            return path;
        home = Path.TrimEndingDirectorySeparator(home);
        if (path.Equals(home, StringComparison.Ordinal))
            return "~";
        var prefix = home + Path.DirectorySeparatorChar;
        return path.StartsWith(prefix, StringComparison.Ordinal)
            ? "~" + path[home.Length..]
            : path;
    }

    private static Emphasis InstallTone(string state) => state switch
    {
        SteamInstallState.Installed => Emphasis.Positive,
        SteamInstallState.Installing or SteamInstallState.Queued => Emphasis.Warning,
        SteamInstallState.FilesCorrupt => Emphasis.Negative,
        SteamInstallState.Unavailable or SteamInstallState.NotInstalled => Emphasis.Muted,
        _ => Emphasis.Neutral,
    };
}

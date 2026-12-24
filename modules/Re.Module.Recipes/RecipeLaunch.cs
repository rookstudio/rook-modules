using Re.Abi;
using Re.GameKit;
using Re.Kernel.Contracts;
using Re.Module.Sdk;
using Re.Product;
using Re.Vocab.Core;

namespace Re.Module.Recipes;

/// <summary>The registered launch route for one recipe install. It describes the exact direct or
/// store-handoff command without writing, and starts only the approved description after the
/// recipe effects gate, the install/running checks and the platform launch gate allow it.</summary>
internal sealed class RecipeInstallLaunch : ILaunchable
{
    internal const string Kind = "recipe:install";

    private readonly RecipeRuntime _runtime;
    private readonly IGameLaunchGate? _launchGate;

    public RecipeInstallLaunch(RecipeRuntime runtime, IGameLaunchGate? launchGate = null)
    {
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _launchGate = launchGate;
    }

    /// <summary>The launch subject for a pack's active/default install state.</summary>
    internal static string InstallSubject(GamePack pack) => pack.Id;

    /// <summary>The launch subject for one exact named profile.</summary>
    internal static string ProfileSubject(GamePack pack, string profileName) =>
        RecipeContent.CanonicalInstanceId(pack, profileName);

    /// <summary>Returns the launch mode for a runnable install, or null when this runtime cannot
    /// really start it. No writes and no launch gate calls happen here.</summary>
    internal static string? CanLaunchCore(
        RecipeRuntime runtime,
        GamePack pack,
        RecipePackStatus status)
    {
        if (runtime.EffectfulRefusal(pack) is not null)
            return null;
        if (status.Running || !status.Installed)
            return null;
        if (RecipeRuntime.IsStoreHandoff(pack))
        {
            var store = runtime.StoreIntegration(pack);
            var appId = RecipeRuntime.StoreIdOf(pack);
            if (store is null || string.IsNullOrWhiteSpace(appId) || !store.IsAvailable)
                return null;
            try
            {
                _ = store.BuildLaunchCommand(new StoreLaunchRequest(appId));
                return "store-handoff";
            }
            catch (Exception exception) when (exception is InvalidOperationException
                or ArgumentException)
            {
                return null;
            }
        }
        if (pack.Launch.Default is not ("direct" or "direct-script" or "loader"))
            return null;
        var plan = RecipeRuntime.PlanDirect(
            pack,
            status.GameDirectory,
            status.Loader.Installed,
            null,
            runtime.StoreIntegration(pack),
            status.App);
        if (plan is null || !RecipeRuntime.IsRegularFile(plan.Program))
            return null;
        if (plan.Mode == "direct-script"
            && (plan.Arguments.Count == 0
                || !RecipeRuntime.IsRegularFile(
                    Path.Combine(status.GameDirectory!, plan.Arguments[0]))))
        {
            return null;
        }
        return plan.Mode;
    }

    /// <inheritdoc />
    public Task<LaunchDescription> DescribeAsync(
        EntityRef subject,
        LaunchRequest request,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();
        var resolved = Resolve(subject, request, ct);
        return Task.FromResult(resolved.Description);
    }

    /// <inheritdoc />
    public Task<ProcessOutcome> StartAsync(
        EntityRef subject,
        LaunchRequest request,
        LaunchDescription approved,
        IProcessStarter starter,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(approved);
        ArgumentNullException.ThrowIfNull(starter);
        return StartCoreAsync(subject, request, approved, starter, ct);
    }

    private async Task<ProcessOutcome> StartCoreAsync(
        EntityRef subject,
        LaunchRequest request,
        LaunchDescription approved,
        IProcessStarter starter,
        CancellationToken ct)
    {
        ResolvedLaunch resolved;
        try
        {
            ct.ThrowIfCancellationRequested();
            resolved = Resolve(subject, request, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (exception is InvalidOperationException
            or ArgumentException
            or IOException
            or UnauthorizedAccessException)
        {
            return Refused(exception.Message);
        }
        if (!Matches(approved, resolved.Description))
            return Refused("The launch command or active profile changed after approval; preview the launch again.");

        if (_launchGate is not null)
        {
            LaunchGateDecision decision;
            try
            {
                decision = await _launchGate
                    .PrepareLaunchAsync(resolved.Pack.EcosystemId, ContentInstanceIds.Single, ct)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                return Refused(
                    $"The launch gate failed: {exception.Message} Run: rl recipe status {resolved.Pack.Id}");
            }
            if (!decision.Allowed)
            {
                var next = string.IsNullOrWhiteSpace(decision.Next)
                    ? $"rl recipe status {resolved.Pack.Id}"
                    : decision.Next;
                var reason = string.IsNullOrWhiteSpace(decision.BlockingReason)
                    ? "The platform launch gate blocked this launch."
                    : decision.BlockingReason;
                return Refused($"{reason} Run: {next}");
            }
        }

        // The gate may await user or platform work. Re-resolve the subject afterwards so a
        // profile switch during the wait cannot start a launch that no longer matches approval.
        ResolvedLaunch confirmed;
        try
        {
            ct.ThrowIfCancellationRequested();
            confirmed = Resolve(subject, request, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (exception is InvalidOperationException
            or ArgumentException
            or IOException
            or UnauthorizedAccessException)
        {
            return Refused(
                $"{exception.Message} The launch subject or active profile changed after "
                + "approval; preview the launch again.");
        }
        if (!Matches(approved, confirmed.Description))
            return Refused("The launch command or active profile changed after approval; preview the launch again.");
        resolved = confirmed;

        if (resolved.Mode == "direct-script"
            && RecipeRuntime.MakeLaunchScriptExecutable(resolved.Pack, resolved.Status) is { } scriptError)
        {
            return Refused($"Could not make the launch script executable: {scriptError}");
        }
        if (resolved.Mode != "store-handoff"
            && (resolved.Plan is null
                || !RecipeRuntime.IsRegularFile(resolved.Plan.Program)
                || resolved.Mode == "direct-script"
                && !RecipeRuntime.IsRegularFile(
                    Path.Combine(resolved.Status.GameDirectory!, resolved.Plan.Arguments[0]))))
        {
            return Refused("The launch target is missing, a directory or a link; refusing to start it.");
        }

        // Start exactly the approved description. The recomputed launch was compared above; the
        // process boundary independently verifies the same expected values.
        var spec = new ProcessSpec(
            approved.Executable,
            approved.Arguments,
            approved.WorkingArea,
            approved.Areas,
            approved.Environment,
            approved.Secrets,
            WaitForExit: approved.Ownership == ProcessOwnership.Platform,
            new Dictionary<string, string>(StringComparer.Ordinal),
            approved.Ownership);
        try
        {
            return await starter.StartAsync(spec, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception
            or InvalidOperationException
            or IOException
            or UnauthorizedAccessException)
        {
            return Refused(exception.Message);
        }
    }

    private ResolvedLaunch Resolve(
        EntityRef subject,
        LaunchRequest request,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ValidateRequest(request);
        if (!string.Equals(subject.Kind, Kind, StringComparison.Ordinal))
            throw new ArgumentException("The subject is not a recipe install launch.", nameof(subject));
        var (packId, profileName) = ParseSubject(subject.Id);
        var pack = _runtime.Find(packId)
            ?? throw new InvalidOperationException($"No recipe pack '{packId}' exists for launch.");
        if (_runtime.EffectfulRefusal(pack) is { } refusal)
            throw new InvalidOperationException(refusal);
        var status = _runtime.Inspect(pack, ct);
        if (!status.Installed)
        {
            throw new InvalidOperationException(
                $"{pack.DisplayName} is not installed in {_runtime.StoreName(pack)}.");
        }
        if (status.Running)
            throw new InvalidOperationException($"{pack.DisplayName} is already running.");
        var activeName = status.ActiveProfile?.Name;
        if (profileName is null && status.ProfileCount > 0 && activeName is null)
        {
            throw new InvalidOperationException(
                "Named profiles exist but none is active. Activate a profile before launching.");
        }
        if (profileName is not null)
        {
            if (!string.Equals(activeName, profileName, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    activeName is null
                        ? $"Profile '{profileName}' is not active. Activate it before launching."
                        : $"Profile '{profileName}' is not the active profile '{activeName}'; "
                            + "activate it or preview the launch again.");
            }
        }

        var args = request.Arguments?.ToArray() ?? [];
        var canonicalProfile = activeName is null
            ? null
            : RecipeContent.CanonicalInstanceId(pack, activeName);
        var instanceId = canonicalProfile ?? ContentInstanceIds.Single;
        var instanceName = activeName ?? pack.DisplayName;
        if (RecipeRuntime.IsStoreHandoff(pack))
        {
            var store = _runtime.StoreIntegration(pack);
            var appId = RecipeRuntime.StoreIdOf(pack);
            if (store is null || string.IsNullOrWhiteSpace(appId))
                throw new InvalidOperationException($"Pack '{pack.Id}' declares no usable store.");
            if (!store.IsAvailable)
                throw new InvalidOperationException($"The {store.DisplayName} client was not found.");
            StoreLaunchCommand command;
            try
            {
                command = store.BuildLaunchCommand(new StoreLaunchRequest(appId, args));
            }
            catch (Exception exception) when (exception is InvalidOperationException
                or ArgumentException)
            {
                throw new InvalidOperationException(exception.Message);
            }
            var description = new LaunchDescription(
                command.Program,
                command.Arguments,
                store.Root ?? status.StoreRoot ?? status.GameDirectory ?? _runtime.LayoutRoot(pack),
                new Dictionary<string, string>(StringComparer.Ordinal),
                new Dictionary<string, SecretRef>(StringComparer.Ordinal),
                ProcessOwnership.Handoff,
                Caveat: $"{store.DisplayName} owns the game process, its compatibility tool and its "
                    + "exit; Rook hands the launch to the store client and does not supervise the game.",
                Play: new PlayDescriptor(
                    pack.EcosystemId,
                    pack.DisplayName,
                    instanceId,
                    instanceName,
                    Version: pack.Version,
                    Loader: _runtime.LoaderLabel(pack),
                    Tracking: PlayTracking.External));
            return new ResolvedLaunch(pack, status, "store-handoff", null, description);
        }

        if (pack.Launch.Default is not ("direct" or "direct-script" or "loader"))
        {
            throw new InvalidOperationException(
                $"Pack '{pack.Id}' defaults to '{pack.Launch.Default}', which this runtime does not implement.");
        }
        var plan = RecipeRuntime.PlanDirect(
            pack,
            status.GameDirectory,
            status.Loader.Installed,
            args,
            _runtime.StoreIntegration(pack),
            status.App)
            ?? throw new InvalidOperationException(
                $"Pack '{pack.Id}' has no executable for this platform.");
        if (!RecipeRuntime.IsRegularFile(plan.Program)
            || plan.Mode == "direct-script"
            && !RecipeRuntime.IsRegularFile(Path.Combine(status.GameDirectory!, plan.Arguments[0])))
        {
            throw new InvalidOperationException(
                "The launch target is missing, a directory or a link; refusing to start it.");
        }
        var environment = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, value) in RecipeRuntime.SafeEnvironment())
            environment[name] = value;
        foreach (var (name, value) in plan.Environment)
            environment[name] = value;
        var direct = new LaunchDescription(
            plan.Program,
            plan.Arguments,
            plan.WorkingDirectory,
            new Dictionary<string, string>(StringComparer.Ordinal),
            new Dictionary<string, SecretRef>(StringComparer.Ordinal),
            ProcessOwnership.Platform,
            Caveat: "The launcher starts this recipe's direct launch; enabled mods load from the "
                + "active profile.",
            Play: new PlayDescriptor(
                pack.EcosystemId,
                pack.DisplayName,
                instanceId,
                instanceName,
                Version: pack.Version,
                Loader: _runtime.LoaderLabel(pack),
                Tracking: PlayTracking.Supervised))
        {
            Environment = environment,
        };
        return new ResolvedLaunch(pack, status, plan.Mode, plan, direct);
    }

    private static void ValidateRequest(LaunchRequest request)
    {
        if (request.ExecutableTarget is not null)
        {
            throw new InvalidOperationException(
                "The recipe launch uses the pack's declared executable and does not accept an "
                + "executable override.");
        }
        if (request.Offline)
        {
            throw new InvalidOperationException(
                "The recipe launch does not support an offline request; the store owns the "
                + "session.");
        }
        if (!string.IsNullOrWhiteSpace(request.ServerAddress) || request.ServerPort is not null)
        {
            throw new InvalidOperationException(
                "The recipe launch does not support a server address or port.");
        }
        if (request.Identity is { } identity
            && (identity.Mode != LaunchIdentityMode.Default || identity.Id is not null))
        {
            throw new InvalidOperationException(
                "The recipe launch does not accept an identity override.");
        }
    }

    private static bool Matches(LaunchDescription approved, LaunchDescription expected) =>
        string.Equals(approved.Executable, expected.Executable, StringComparison.Ordinal)
        && string.Equals(approved.WorkingArea, expected.WorkingArea, StringComparison.Ordinal)
        && approved.Ownership == expected.Ownership
        && approved.Arguments.SequenceEqual(expected.Arguments, StringComparer.Ordinal)
        && SameContent(approved.Areas, expected.Areas)
        && SameContent(approved.Environment, expected.Environment)
        && SameContent(approved.Secrets, expected.Secrets)
        && string.Equals(approved.Play?.GameId, expected.Play?.GameId, StringComparison.Ordinal)
        && string.Equals(
            approved.Play?.InstanceId, expected.Play?.InstanceId, StringComparison.Ordinal);

    private static bool SameContent<T>(
        IReadOnlyDictionary<string, T> left,
        IReadOnlyDictionary<string, T> right) =>
        left.Count == right.Count
        && left.All(pair => right.TryGetValue(pair.Key, out var value)
            && EqualityComparer<T>.Default.Equals(pair.Value, value));

    private static ProcessOutcome Refused(string error) => new(
        Started: false,
        Successful: false,
        ExitCode: null,
        StandardOutput: null,
        StandardError: null,
        Error: error,
        Duration: TimeSpan.Zero);

    internal static (string PackId, string? ProfileName) ParseSubject(string subject)
    {
        if (string.IsNullOrWhiteSpace(subject))
            throw new ArgumentException("A recipe launch subject is required.", nameof(subject));
        var text = subject.Trim();
        var separator = text.IndexOf('/', StringComparison.Ordinal);
        string packId;
        string? profileName;
        if (separator < 0)
        {
            packId = text;
            profileName = null;
        }
        else
        {
            packId = text[..separator];
            profileName = text[(separator + 1)..];
            if (profileName.Length == 0
                || profileName.Contains('/', StringComparison.Ordinal)
                || !PathSafety.TryFileStem(profileName, 64, out _))
            {
                throw new InvalidOperationException(
                    $"'{subject}' is not a recipe install or profile launch subject.");
            }
        }
        if (packId.StartsWith("eco:", StringComparison.Ordinal))
            packId = packId[4..];
        if (string.IsNullOrWhiteSpace(packId))
            throw new InvalidOperationException($"'{subject}' does not name a recipe pack.");
        return (packId, profileName);
    }

    private sealed record ResolvedLaunch(
        GamePack Pack,
        RecipePackStatus Status,
        string Mode,
        RecipeLaunchPlan? Plan,
        LaunchDescription Description);
}

/// <summary>Registers the recipe launch subject and its launch/storage contributions.</summary>
internal sealed class RecipeLaunchPlugin(RecipeRuntime runtime, RecipeInstallLaunch launch) : IPlugin
{
    internal static readonly PluginId Id = new("re.product.recipes.launch");

    public void Configure(IPluginBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Contribute(
            VocabularyPoints.SubjectKinds,
            new SubjectKindDeclaration(
                RecipeInstallLaunch.Kind,
                [Aspects.Launchable],
                "Recipe install launch"));
        builder.Export<ILaunchable>(_ => launch);
        builder.Export<IStorageBoundaryProvider>(_ => new RecipeLaunchStorage(runtime));
    }

    public Task ActivateAsync(IActivationContext context, CancellationToken ct) =>
        Task.CompletedTask;

    public Task DeactivateAsync(CancellationToken ct) => Task.CompletedTask;
}

/// <summary>The filesystem authority a recipe launch asks for: the store root and game install
/// (borrowed) plus the launcher's own profile layout (owned). It never claims the store's width.</summary>
internal sealed class RecipeLaunchStorage(RecipeRuntime runtime) : IStorageBoundaryProvider
{
    public Task<StorageBoundaryDeclaration> DescribeAsync(
        EntityRef subject,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!string.Equals(subject.Kind, RecipeInstallLaunch.Kind, StringComparison.Ordinal))
            throw new ArgumentException("The subject is not a recipe install launch.", nameof(subject));
        var (packId, _) = RecipeInstallLaunch.ParseSubject(subject.Id);
        var pack = runtime.Find(packId);
        if (pack is null)
            return Task.FromResult(new StorageBoundaryDeclaration([], []));
        var status = runtime.Inspect(pack, ct);
        var roots = new List<WritableRootDeclaration>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Add(string? path, Custody custody)
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path))
                return;
            var full = Path.GetFullPath(path);
            if (seen.Add(full))
                roots.Add(new WritableRootDeclaration("fs", full, custody));
        }
        Add(runtime.StoreIntegration(pack)?.Root ?? status.StoreRoot, Custody.Borrowed);
        Add(status.GameDirectory, Custody.Borrowed);
        Add(runtime.LayoutRoot(pack), Custody.Owned);
        return Task.FromResult(new StorageBoundaryDeclaration(roots, []));
    }
}

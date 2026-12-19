using Re.Abi;
using Re.Contracts.Commands;
using Re.Module.Sdk;
using Re.Platform;
using Re.Product;
using Re.Vocab.Core;

[assembly: LauncherModuleContract(ModuleContract.Version)]

namespace Re.Module.Dev;

/// <summary>Version of the typed <see cref="ProductCommandResult.Payload"/> contract declared by
/// every developer view. Additive fields keep the version; incompatible shape changes bump it.</summary>
internal static class DevPayload
{
    public const int SchemaVersion = 1;
}

/// <summary>The typed machine payload of <c>dev profile</c>.</summary>
internal sealed record DevProfileView(
    string Launcher,
    string Bundle,
    string Data,
    string ActiveRoot,
    string DaemonSocket,
    bool IsDaemon)
{
    public int PayloadSchemaVersion { get; init; } = DevPayload.SchemaVersion;
}

/// <summary>The typed machine payload of <c>dev environment</c>.</summary>
internal sealed record DevEnvironmentView(
    string Launcher,
    string EdgePort,
    string DaemonSocket,
    string? ProfileRoot,
    string? TokenFile)
{
    public int PayloadSchemaVersion { get; init; } = DevPayload.SchemaVersion;
}

/// <summary>Optional developer tooling. It inspects host/profile facts, packs and stages an exact
/// module package in a temporary root, audits that package, and starts the real desktop launcher
/// against the active isolated profile. It never edits the user module root or acts as a second
/// host. The module is deliberately separate from the base launcher so a normal installation does
/// not carry developer commands.</summary>
public sealed class DevModule : ILauncherModule
{
    /// <inheritdoc />
    public string Id => "dev";

    /// <inheritdoc />
    public IReadOnlyList<ModuleCommandGroup> Groups =>
    [
        new("dev", "Inspect, run, audit and open an isolated developer module", 40),
    ];

    /// <inheritdoc />
    public void Configure(IModuleConfiguration builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var info = builder.Services.Require<IHostInfo>();
        var environment = builder.Services.Require<IPlatformEnvironment>();
        builder.AddPlugin(
            DevProductPlugin.Id,
            new DevProductPlugin(new DevOperations(info, environment)));
    }
}

/// <summary>Reports the active profile, exports the environment a child launcher/edge should use,
/// and diagnoses the profile/port wiring.</summary>
internal interface IDevOperations : IProductOperations;

internal sealed partial class DevOperations(
    IHostInfo info,
    IPlatformEnvironment environment) : IDevOperations
{
    public Task<ProductCommandResult> ExecuteAsync(
        string operation,
        object input,
        IExecutionContext context,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return operation switch
        {
            "dev.profile" => Task.FromResult(Profile()),
            "dev.environment" => Task.FromResult(Environment()),
            "dev.doctor" => DoctorAsync(ct),
            "dev.logs" => Task.FromResult(Logs((DevLogsInput)input)),
            "dev.inspect" => Task.FromResult(Inspect((DevInspectInput)input)),
            "dev.compat" => Task.FromResult(Compat((DevCompatInput)input)),
            "dev.diff" => Task.FromResult(Diff((DevDiffInput)input)),
            "dev.verify" => VerifyAsync((DevVerifyInput)input, ct),
            "dev.run" => RunAsync((DevRunInput)input, ct),
            "dev.scenario" => ScenarioAsync((DevScenarioInput)input, ct),
            "dev.test" => TestAsync((DevTestInput)input, ct),
            "dev.audit" => AuditAsync((DevAuditInput)input, ct),
            "dev.watch" => WatchAsync((DevWatchInput)input, ct),
            "dev.bench" => BenchAsync((DevBenchInput)input, ct),
            "dev.gui" => GuiAsync((DevGuiInput)input, ct),
            "dev.fixture.list" => Task.FromResult(FixtureList()),
            "dev.fixture.install" => Task.FromResult(FixtureInstall((DevFixtureInstallInput)input)),
            "dev.fixture.remove" => Task.FromResult(FixtureRemove((DevFixtureRemoveInput)input)),
            "dev.registry.check" => RegistryCheckAsync((DevRegistryCheckInput)input, ct),
            "dev.registry.add" => Task.FromResult(RegistryAdd((DevRegistryAddInput)input)),
            "dev.registry.remove" => Task.FromResult(RegistryRemove((DevRegistryRemoveInput)input)),
            _ => Task.FromResult(ProductCommandResult.Failure(
                $"Unknown developer operation '{operation}'.")),
        };
    }

    private ProductCommandResult Profile() =>
        new(
            true,
            [
                new ResultField("Launcher", info.Executable),
                new ResultField("Bundle", info.BaseDirectory),
                new ResultField("Data", info.ProductData),
                new ResultField("Active root", info.ActiveRoot ?? "(per-user)"),
                new ResultField("Daemon socket", info.DaemonSocket),
                new ResultField("Daemon", info.IsDaemon ? "yes" : "no"),
            ],
            new DevProfileView(
                info.Executable,
                info.BaseDirectory,
                info.ProductData,
                info.ActiveRoot ?? "(per-user)",
                info.DaemonSocket,
                info.IsDaemon));

    private ProductCommandResult Environment()
    {
        var port = environment.GetEnvironmentVariable("ROOKD_PORT");
        var token = environment.GetEnvironmentVariable("ROOKD_TOKEN_FILE");
        var values = new List<ResultField>
        {
            new("ROOK_RL", info.Executable),
            new("ROOKD_PORT", string.IsNullOrWhiteSpace(port) ? "47654" : port),
            new("ROOK_RL_DAEMON_SOCKET", info.DaemonSocket),
        };
        if (info.ActiveRoot is { } root)
            values.Add(new ResultField("RL_PROFILE", root));
        if (!string.IsNullOrWhiteSpace(token))
            values.Add(new ResultField("ROOKD_TOKEN_FILE", token));
        return new ProductCommandResult(
            true,
            values,
            new DevEnvironmentView(
                info.Executable,
                string.IsNullOrWhiteSpace(port) ? "47654" : port,
                info.DaemonSocket,
                info.ActiveRoot,
                string.IsNullOrWhiteSpace(token) ? null : token));
    }

}

internal sealed class DevProductPlugin(IDevOperations operations) : IPlugin
{
    internal static readonly PluginId Id = new("re.product.dev");

    public void Configure(IPluginBuilder builder)
    {
        PayloadMetadata.Register(DevJsonContext.Default);
        builder.Export<IDevOperations>(_ => operations);
        builder.AddCommand<DevProfileCommand, DevProfileInput, ProductCommandResult>();
        builder.AddCommand<DevEnvironmentCommand, DevEnvironmentInput, ProductCommandResult>();
        builder.AddCommand<DevDoctorCommand, DevDoctorInput, ProductCommandResult>();
        builder.AddCommand<DevLogsCommand, DevLogsInput, ProductCommandResult>();
        builder.AddCommand<DevInspectCommand, DevInspectInput, ProductCommandResult>();
        builder.AddCommand<DevCompatCommand, DevCompatInput, ProductCommandResult>();
        builder.AddCommand<DevDiffCommand, DevDiffInput, ProductCommandResult>();
        builder.AddCommand<DevVerifyCommand, DevVerifyInput, ProductCommandResult>();
        builder.AddCommand<DevRunCommand, DevRunInput, ProductCommandResult>();
        builder.AddCommand<DevScenarioCommand, DevScenarioInput, ProductCommandResult>();
        builder.AddCommand<DevTestCommand, DevTestInput, ProductCommandResult>();
        builder.AddCommand<DevAuditCommand, DevAuditInput, ProductCommandResult>();
        builder.AddCommand<DevWatchCommand, DevWatchInput, ProductCommandResult>();
        builder.AddCommand<DevBenchCommand, DevBenchInput, ProductCommandResult>();
        builder.AddCommand<DevGuiCommand, DevGuiInput, ProductCommandResult>();
        builder.AddCommand<DevFixtureListCommand, DevFixtureListInput, ProductCommandResult>();
        builder.AddCommand<DevFixtureInstallCommand, DevFixtureInstallInput, ProductCommandResult>();
        builder.AddCommand<DevFixtureRemoveCommand, DevFixtureRemoveInput, ProductCommandResult>();
        builder.AddCommand<DevRegistryCheckCommand, DevRegistryCheckInput, ProductCommandResult>();
        builder.AddCommand<DevRegistryAddCommand, DevRegistryAddInput, ProductCommandResult>();
        builder.AddCommand<DevRegistryRemoveCommand, DevRegistryRemoveInput, ProductCommandResult>();
    }

    public Task ActivateAsync(IActivationContext context, CancellationToken ct) =>
        Task.CompletedTask;

    public Task DeactivateAsync(CancellationToken ct) => Task.CompletedTask;
}

/// <summary>Shows the launcher, profile roots and daemon endpoint the current process uses.</summary>
[Payload(typeof(DevProfileView))]
[Command("re.dev/dev.profile", Summary = "Show the active developer profile",
    Description =
        "Print the running launcher, bundle directory, product data, active profile root and daemon "
        + "socket. Read-only; use --json for the machine surface.",
    Examples = new[] { "rl --profile /tmp/rook-dev dev profile" })]
internal sealed class DevProfileCommand(IDevOperations service)
    : ProductCommand<IDevOperations, DevProfileInput>(service, "dev.profile");

/// <summary>Input for the profile view.</summary>
internal sealed record DevProfileInput();

/// <summary>Exports the environment a child launcher or rookd should inherit.</summary>
[Payload(typeof(DevEnvironmentView))]
[Command("re.dev/dev.environment", Summary = "Show the developer launch environment",
    Description =
        "Print the launcher, profile root, edge port and daemon socket a development command should "
        + "inherit. Values are informational; read --json fields when composing a child process.",
    Examples = new[] { "rl --profile /tmp/rook-dev dev environment" })]
internal sealed class DevEnvironmentCommand(IDevOperations service)
    : ProductCommand<IDevOperations, DevEnvironmentInput>(service, "dev.environment");

/// <summary>Input for the environment view.</summary>
internal sealed record DevEnvironmentInput();

/// <summary>Checks the developer profile, launcher and port wiring.</summary>
[Payload(typeof(DevDoctorView))]
[Command("re.dev/dev.doctor", Summary = "Check the developer profile",
    Description =
        "Report whether the current process is isolated, whether the launcher and bundle resolve, "
        + "and which port/socket a child edge would use. A warning is a fact, not a repair.",
    Examples = new[] { "rl --profile /tmp/rook-dev dev doctor" })]
internal sealed class DevDoctorCommand(IDevOperations service)
    : ProductCommand<IDevOperations, DevDoctorInput>(service, "dev.doctor");

/// <summary>Input for the doctor view.</summary>
internal sealed record DevDoctorInput();

/// <summary>Reads the profile daemon and process session logs without following them.</summary>
[Payload(typeof(DevLogsView))]
[Command("re.dev/dev.logs", Summary = "Show the profile daemon and session logs",
    Execution = CommandExecution.ReadOnly,
    Description =
        "Print the last 100 lines of the active profile's daemon log, or list the process session "
        + "logs. --tail bounds the daemon lines to 1..2000, --daemon selects the daemon log and "
        + "--sessions lists session id, size and last write. A missing log is a normal result, not "
        + "an error; paths outside the profile runtime root are never read.",
    Examples = new[]
    {
        "rl --profile /tmp/rook-dev dev logs",
        "rl --profile /tmp/rook-dev dev logs --tail 200",
        "rl --profile /tmp/rook-dev dev logs --sessions",
        "rl --profile /tmp/rook-dev dev logs --daemon",
    })]
internal sealed class DevLogsCommand(IDevOperations service)
    : ProductCommand<IDevOperations, DevLogsInput>(service, "dev.logs");

/// <summary>Input for the read-only profile log view.</summary>
internal sealed record DevLogsInput(
    [property: Option("--tail", help: "Daemon log lines to show, 1..2000 (default 100).")]
    string? Tail = null,
    [property: Flag("--daemon", help: "Show the daemon log.")]
    bool Daemon = false,
    [property: Flag("--sessions", help: "List process session logs.")]
    bool Sessions = false);

/// <summary>Reads a module source tree or package manifest without executing it.</summary>
[Payload(typeof(DevInspectView))]
[Command("re.dev/dev.inspect", Summary = "Inspect a module source tree or package",
    Execution = CommandExecution.ReadOnly,
    Description =
        "Print the manifest, package digest, byte size, file count and source/package shape for a "
        + "module directory or .tar.gz. Read-only: no assembly is loaded and no source is built.",
    Examples = new[]
    {
        "rl dev inspect ~/src/Acme.Game",
        "rl dev inspect ./artifacts/modules/acme-game-1.0.0.tar.gz",
    })]
internal sealed class DevInspectCommand(IDevOperations service)
    : ProductCommand<IDevOperations, DevInspectInput>(service, "dev.inspect");

/// <summary>Input for the static module inspection.</summary>
internal sealed record DevInspectInput(
    [property: Argument("project", help: "Module directory or .tar.gz package.")]
    string Project);

/// <summary>Checks a module manifest against this host without loading or executing it.</summary>
[Payload(typeof(DevCompatView))]
[Command("re.dev/dev.compat", Summary = "Check a module against this host",
    Execution = CommandExecution.ReadOnly,
    Description =
        "Compare a module directory or .tar.gz manifest with the running host: module contract, "
        + "manifest schema, minHostApi, execution mode and current platform. It is static and never "
        + "loads the assembly. A manifest contractVersion mismatch only warns because the assembly "
        + "reference is authoritative; an unsupported host API, schema, execution mode or platform "
        + "fails the command.",
    Examples = new[]
    {
        "rl dev compat ~/src/Acme.Game",
        "rl dev compat ./artifacts/modules/acme-game-1.0.0.tar.gz",
    })]
internal sealed class DevCompatCommand(IDevOperations service)
    : ProductCommand<IDevOperations, DevCompatInput>(service, "dev.compat");

/// <summary>Input for the static module/host compatibility check.</summary>
internal sealed record DevCompatInput(
    [property: Argument("project", help: "Module directory or .tar.gz package.")]
    string Project);

/// <summary>Compares two module source trees or packages without executing them.</summary>
[Payload(typeof(DevDiffView))]
[Command("re.dev/dev.diff", Summary = "Compare two module source trees or packages",
    Execution = CommandExecution.ReadOnly,
    Description =
        "Compare manifest fields, package digests and relative file hashes for two module "
        + "directories or .tar.gz packages. Read-only: nothing is loaded, built or written. "
        + "--fail-on-change makes a difference the command's failure for CI.",
    Examples = new[]
    {
        "rl dev diff ./old ./new",
        "rl dev diff ./old.tar.gz ./new.tar.gz --fail-on-change",
    })]
internal sealed class DevDiffCommand(IDevOperations service)
    : ProductCommand<IDevOperations, DevDiffInput>(service, "dev.diff");

/// <summary>Input for the static module comparison.</summary>
internal sealed record DevDiffInput(
    [property: Argument("left", help: "Left module directory or .tar.gz package.")]
    string Left,
    [property: Argument("right", help: "Right module directory or .tar.gz package.")]
    string Right,
    [property: Flag("--fail-on-change", help: "Fail when the snapshots differ.")]
    bool FailOnChange = false);

/// <summary>Delegates trust, digest and ABI verification to the native module command.</summary>
[Payload(typeof(DevVerifyView))]
[Command("re.dev/dev.verify", Summary = "Verify a module package without installing it",
    Execution = CommandExecution.LongRunning,
    Description =
        "Run `rl module verify` against a module directory or .tar.gz in a temporary profile. "
        + "It checks the manifest, assembly digest, signature against the selected trust policy and "
        + "declared dependencies without loading package code unless --load is passed. A trust key "
        + "narrows admission to that publisher.",
    Examples = new[]
    {
        "rl dev verify ./artifacts/modules/acme-game-1.0.0.tar.gz",
        "rl dev verify ./acme.tar.gz --trust-key publisher-public.pem",
        "rl dev verify ./acme --load",
    })]
internal sealed class DevVerifyCommand(IDevOperations service)
    : ProductCommand<IDevOperations, DevVerifyInput>(service, "dev.verify");

/// <summary>Input for native package verification.</summary>
internal sealed record DevVerifyInput(
    [property: Argument("project", help: "Module directory or .tar.gz package.")]
    string Project,
    [property: Option("--trust-key", help: "Publisher public key (PEM) for admission.")]
    string? TrustKey = null,
    [property: Flag("--load", help: "Stage the package and run the production loader.")]
    bool Load = false,
    [property: Flag("--keep", help: "Keep the temporary verification root and print its path.")]
    bool Keep = false);

/// <summary>Packs an exact module and runs a nested launcher against a temporary module root.</summary>
[Payload(typeof(DevRunView))]
[Command("re.dev/dev.run", Summary = "Run a module against an isolated development root",
    Execution = CommandExecution.LongRunning,
    Description =
        "Pack a module source tree (or accept an archive), extract it into a temporary root beside "
        + "the launcher's bundled modules, and run the real launcher with RL_MODULES pointing at "
        + "that root. The active profile is required; user-installed modules are never touched. "
        + "Arguments after '--' go to the nested launcher (default: commands).",
    Examples = new[]
    {
        "rl --profile /tmp/rook-dev dev run ~/src/Acme.Game -- --json commands",
        "rl --profile /tmp/rook-dev dev run ./Acme.Game -- --json acme --help",
    })]
internal sealed class DevRunCommand(IDevOperations service)
    : ProductCommand<IDevOperations, DevRunInput>(service, "dev.run");

/// <summary>Runs a JSON list of launcher commands against one staged module.</summary>
[Payload(typeof(DevScenarioView))]
[Command("re.dev/dev.scenario", Summary = "Run a multi-command scenario against a module",
    Execution = CommandExecution.LongRunning,
    Description =
        "Pack or accept one module, stage it with bundled modules and the installed fixture, then "
        + "run each argument array in the JSON script as a nested launcher command against the same "
        + "temporary profile. --install uses the native installer instead of RL_MODULES. The run "
        + "stops at the first failure unless --continue is passed.",
    Examples = new[]
    {
        "rl dev scenario ~/src/Acme.Game ./scenario.json",
        "rl dev scenario ~/src/Acme.Game ./scenario.json --install --continue",
    })]
internal sealed class DevScenarioCommand(IDevOperations service)
    : ProductCommand<IDevOperations, DevScenarioInput>(service, "dev.scenario");

/// <summary>Input for a multi-command scenario run.</summary>
internal sealed record DevScenarioInput(
    [property: Argument("project", help: "Module directory or .tar.gz package.")]
    string Project,
    [property: Argument("script", help: "JSON array of launcher argument arrays.")]
    string Script,
    [property: Flag("--install", help: "Install the packed module into the temporary profile.")]
    bool Install = false,
    [property: Flag("--no-fixtures", help: "Do not copy the installed dev fixture module.")]
    bool NoFixtures = false,
    [property: Flag("--continue", help: "Continue after a failed command.")]
    bool ContinueOnFailure = false,
    [property: Flag("--keep", help: "Keep the temporary scenario root and print its path.")]
    bool Keep = false);

/// <summary>Input for the nested development run.</summary>
internal sealed record DevRunInput(
    [property: Argument("project", help: "Module directory or .tar.gz package.")]
    string Project,
    [property: Flag("--tests", help: "Run the module test project before packing.")]
    bool Tests = false,
    [property: Flag("--keep", help: "Keep the temporary module root and print its path.")]
    bool Keep = false,
    [property: Flag("--no-fixtures", help: "Do not copy the installed dev fixture module.")]
    bool NoFixtures = false,
    [property: Flag("--ephemeral", help: "Use a temporary profile instead of the active product data.")]
    bool Ephemeral = false,
    [property: Flag("--install", help: "Install the packed module into the isolated profile.")]
    bool Install = false,
    [property: Passthrough] string[]? Arguments = null);

/// <summary>Runs the native source, package, trust and registry gates plus the static policy.</summary>
[Payload(typeof(DevAuditView))]
[Command("re.dev/dev.audit", Summary = "Audit a module source tree",
    Execution = CommandExecution.LongRunning,
    Description =
        "Run the static source policy, rl module check, pack the exact archive, verify the package "
        + "(optionally loading it), and check a one-entry registry. Tests run by default. "
        + "--tier draft|preview|publish selects the gate; publish requires --sign and --trust-key "
        + "and rejects every warning.",
    Examples = new[]
    {
        "rl dev audit ~/src/Acme.Game",
        "rl dev audit ~/src/Acme.Game --tier preview",
        "rl dev audit ~/src/Acme.Game --tier publish --sign publisher.pem --trust-key publisher-public.pem",
    })]
internal sealed class DevAuditCommand(IDevOperations service)
    : ProductCommand<IDevOperations, DevAuditInput>(service, "dev.audit");

/// <summary>Input for the module audit.</summary>
internal sealed record DevAuditInput(
    [property: Argument("project", help: "Module directory.")]
    string Project,
    [property: Flag("--no-tests", help: "Skip the module test project.")]
    bool NoTests = false,
    [property: Flag("--load", help: "Load the packed module in the native host before accepting it.")]
    bool Load = false,
    [property: Option("--tier", help: "draft (default), preview or publish.")]
    string? Tier = null,
    [property: Flag("--publish", help: "Compatibility alias for --tier publish.")]
    bool Publish = false,
    [property: Option("--sign", help: "Publisher ECDSA P-256 private key for the package.")]
    string? Sign = null,
    [property: Option("--trust-key", help: "Publisher public key for package and registry verification.")]
    string? TrustKey = null,
    [property: Flag("--keep", help: "Keep the temporary audit root and print its path.")]
    bool Keep = false,
    [property: Option("--report", help: "Write the JSON scorecard to this file.")]
    string? Report = null);

/// <summary>Watches a module source tree and reruns one shipping gate on change.</summary>
[Payload(typeof(DevWatchView))]
[Command("re.dev/dev.watch", Summary = "Watch a module and rerun a gate when sources change",
    Execution = CommandExecution.LongRunning,
    Description =
        "Run once immediately, then poll the source tree and rerun only when paths, byte lengths "
        + "or last-write times change. Each run delegates to the current launcher against the "
        + "active isolated profile: `dev test` (default), `module check --tests`, or "
        + "`dev audit --tier draft`. Runs never overlap and a failed run keeps watching. "
        + "--interval bounds polling to 1..60 seconds, --max-runs stops after N runs (0 is "
        + "unlimited) and --once runs exactly once and exits with that run's status.",
    Examples = new[]
    {
        "rl --profile /tmp/rook-dev dev watch ~/src/Acme.Game",
        "rl --profile /tmp/rook-dev dev watch ~/src/Acme.Game --command check --interval 1",
        "rl --profile /tmp/rook-dev dev watch ~/src/Acme.Game --once",
        "rl --profile /tmp/rook-dev dev watch ~/src/Acme.Game --max-runs 10",
    })]
internal sealed class DevWatchCommand(IDevOperations service)
    : ProductCommand<IDevOperations, DevWatchInput>(service, "dev.watch");

/// <summary>Input for the source-tree watcher.</summary>
internal sealed record DevWatchInput(
    [property: Argument("project", help: "Module source directory.")]
    string Project,
    [property: Option("--command", help: "test (default), check or audit.")]
    string? Command = null,
    [property: Option("--interval", help: "Poll interval in seconds, 1..60 (default 2).")]
    int Interval = 2,
    [property: Flag("--once", help: "Run once and exit with that run's status.")]
    bool Once = false,
    [property: Option("--max-runs", help: "Stop after N runs; 0 is unlimited (1..100).")]
    int MaxRuns = 0);

/// <summary>Measures the native source check and package stages in fresh temporary roots.</summary>
[Payload(typeof(DevBenchView))]
[Command("re.dev/dev.bench", Summary = "Benchmark a module's check and pack stages",
    Execution = CommandExecution.LongRunning,
    Description =
        "Measure `rl module check` (a plain source build, no tests) and `rl module pack` with a "
        + "fresh temporary workspace per run. Report run count, min/median/max milliseconds and "
        + "package bytes for each stage as a table or a typed --json payload. No module code "
        + "executes and the active user tree is never written. --runs bounds the sample to 1..10.",
    Examples = new[]
    {
        "rl dev bench ~/src/Acme.Game",
        "rl dev bench ~/src/Acme.Game --runs 5",
        "rl --json dev bench ~/src/Acme.Game --runs 1",
    })]
internal sealed class DevBenchCommand(IDevOperations service)
    : ProductCommand<IDevOperations, DevBenchInput>(service, "dev.bench");

/// <summary>Input for the source check/pack benchmark.</summary>
internal sealed record DevBenchInput(
    [property: Argument("project", help: "Module source directory.")]
    string Project,
    [property: Option("--runs", help: "Sample count, 1..10 (default 3).")]
    int Runs = 3);

/// <summary>Starts the real desktop launcher against the active isolated profile.</summary>
[Payload(typeof(DevGuiView))]
[Command("re.dev/dev.gui", Summary = "Open the desktop shell against the developer profile",
    Execution = CommandExecution.LongRunning,
    Description =
        "Run the installed desktop run.sh, or a source checkout's scripts/desktop.sh, with "
        + "RL_PROFILE and ROOKD_PORT. The script owns rookd and the desktop process; this command "
        + "does not implement a second host. --dry-run resolves the launcher and prints the plan.",
    Examples = new[]
    {
        "rl --profile /tmp/rook-dev dev gui",
        "rl --profile /tmp/rook-dev dev gui --port 47655",
        "rl --profile /tmp/rook-dev dev gui --dry-run",
    })]
internal sealed class DevGuiCommand(IDevOperations service)
    : ProductCommand<IDevOperations, DevGuiInput>(service, "dev.gui");

/// <summary>Input for the desktop development launch.</summary>
internal sealed record DevGuiInput(
    [property: Option("--port", help: "rookd port; defaults to ROOKD_PORT or 47654.")]
    string? Port = null,
    [property: Option("--launcher", help: "Desktop launcher script, for example run.sh or scripts/desktop.sh.")]
    string? Launcher = null,
    [property: Flag("--dry-run", help: "Resolve the launcher and print the environment without running it.")]
    bool DryRun = false);

/// <summary>Lists the deterministic fixtures available to a developer profile.</summary>
[Payload(typeof(DevFixtureListView))]
[Command("re.dev/dev.fixture.list", Summary = "List developer fixtures",
    Execution = CommandExecution.ReadOnly,
    Description =
        "Show the fixture module installed in the active profile and the built-in fixture names. "
        + "Fixtures load through the production loader on the next launcher start.",
    Examples = new[] { "rl --profile /tmp/rook-dev dev fixture list" })]
internal sealed class DevFixtureListCommand(IDevOperations service)
    : ProductCommand<IDevOperations, DevFixtureListInput>(service, "dev.fixture.list");

/// <summary>Input for the fixture list.</summary>
internal sealed record DevFixtureListInput();

/// <summary>Installs one deterministic fixture module into the active developer profile.</summary>
[Payload(typeof(DevFixtureView))]
[Command("re.dev/dev.fixture.install", Summary = "Install a developer fixture",
    Execution = CommandExecution.LongRunning,
    Description =
        "Write the built-in fixture module beside the dev package and install it into the active "
        + "profile's user-modules root. The fixture has its own manifest and entry point and is "
        + "loaded by the production loader on the next start. It is never installed in a normal "
        + "profile.",
    Examples = new[] { "rl --profile /tmp/rook-dev dev fixture install fake-game" })]
internal sealed class DevFixtureInstallCommand(IDevOperations service)
    : ProductCommand<IDevOperations, DevFixtureInstallInput>(service, "dev.fixture.install");

/// <summary>Input for installing a fixture.</summary>
internal sealed record DevFixtureInstallInput(
    [property: Argument("name", help: "Fixture name, for example fake-game.")]
    string Name);

/// <summary>Removes the fixture module from the active developer profile.</summary>
[Payload(typeof(DevFixtureView))]
[Command("re.dev/dev.fixture.remove", Summary = "Remove developer fixtures",
    Execution = CommandExecution.LongRunning,
    Description =
        "Delete the installed fixture module from the active profile's user-modules root. Omit "
        + "the name or pass 'all' to remove every fixture.",
    Examples = new[] { "rl --profile /tmp/rook-dev dev fixture remove" })]
internal sealed class DevFixtureRemoveCommand(IDevOperations service)
    : ProductCommand<IDevOperations, DevFixtureRemoveInput>(service, "dev.fixture.remove");

/// <summary>Input for removing a fixture.</summary>
internal sealed record DevFixtureRemoveInput(
    [property: Argument("name", required: false, help: "Fixture name, or 'all'.")]
    string? Name = null);

/// <summary>Runs the native registry gate against a directory.</summary>
[Payload(typeof(DevRegistryView))]
[Command("re.dev/dev.registry.check", Summary = "Validate a module registry",
    Execution = CommandExecution.ReadOnly,
    Description =
        "Delegate to the native `rl module registry check` gate. It verifies package containment, "
        + "archive digests, manifests, dependencies, ABI, provenance and signatures without loading "
        + "package code. Unsigned packages require --allow-unsigned; a trust key narrows admission "
        + "to that publisher.",
    Examples = new[]
    {
        "rl dev registry check ./registry --allow-unsigned",
        "rl dev registry check ./registry --trust-key publisher-public.pem",
    })]
internal sealed class DevRegistryCheckCommand(IDevOperations service)
    : ProductCommand<IDevOperations, DevRegistryCheckInput>(service, "dev.registry.check");

/// <summary>Input for the native registry gate.</summary>
internal sealed record DevRegistryCheckInput(
    [property: Argument("directory", help: "Registry directory containing source.json, modules and packages.")]
    string Directory,
    [property: Option("--trust-key", help: "Publisher public key (PEM) for signed admission.")]
    string? TrustKey = null,
    [property: Flag("--allow-unsigned", help: "Allow unsigned packages in a draft registry.")]
    bool AllowUnsigned = false);

/// <summary>Adds one packed module to a local child registry.</summary>
[Payload(typeof(DevRegistryAddView))]
[Command("re.dev/dev.registry.add", Summary = "Add a package to a local module registry",
    Execution = CommandExecution.LongRunning,
    Description =
        "Copy a packed .tar.gz into <registry>/packages and write <registry>/modules/<id>.json "
        + "with the package digest, manifest requirement ranges and optional display metadata. "
        + "--replace overwrites an existing entry or a package with a different digest. It does "
        + "not sign the registry; run dev registry check before publishing.",
    Examples = new[]
    {
        "rl dev registry add ./registry ./artifacts/modules/acme-game-1.0.0.tar.gz",
        "rl dev registry add ./registry ./acme-1.1.0.tar.gz --replace --group games",
    })]
internal sealed class DevRegistryAddCommand(IDevOperations service)
    : ProductCommand<IDevOperations, DevRegistryAddInput>(service, "dev.registry.add");

/// <summary>Input for adding one package to a local registry.</summary>
internal sealed record DevRegistryAddInput(
    [property: Argument("registry", help: "Child registry directory with modules/ and packages/.")]
    string Registry,
    [property: Argument("package", help: "Packed .tar.gz module package.")]
    string Package,
    [property: Option("--display-name", help: "Registry display name; defaults to the module id.")]
    string? DisplayName = null,
    [property: Option("--summary", help: "Registry summary shown before download.")]
    string? Summary = null,
    [property: Option("--group", help: "Registry group, for example providers or games.")]
    string? Group = null,
    [property: Option("--tags", help: "Comma-separated discovery tags.")]
    string? Tags = null,
    [property: Option("--license", help: "SPDX license identifier.")]
    string? License = null,
    [property: Option("--homepage", help: "Project homepage URL.")]
    string? Homepage = null,
    [property: Option("--source", help: "Source repository URL.")]
    string? Source = null,
    [property: Flag("--optional", help: "Mark the module optional in a registry UI.")]
    bool Optional = false,
    [property: Flag("--default", help: "Mark the module selected by default.")]
    bool Default = false,
    [property: Flag("--replace", help: "Overwrite an existing entry or package digest.")]
    bool Replace = false);

/// <summary>Removes one package entry from a local child registry.</summary>
[Payload(typeof(DevRegistryRemoveView))]
[Command("re.dev/dev.registry.remove", Summary = "Remove a package from a local module registry",
    Execution = CommandExecution.LongRunning,
    Description =
        "Delete <registry>/modules/<id>.json and its package unless another entry references the "
        + "same package. --keep-package removes only the entry. The command does not sign or "
        + "re-sign the registry.",
    Examples = new[]
    {
        "rl dev registry remove ./registry acme.game",
        "rl dev registry remove ./registry acme.game --keep-package",
    })]
internal sealed class DevRegistryRemoveCommand(IDevOperations service)
    : ProductCommand<IDevOperations, DevRegistryRemoveInput>(service, "dev.registry.remove");

/// <summary>Input for removing one package from a local registry.</summary>
internal sealed record DevRegistryRemoveInput(
    [property: Argument("registry", help: "Child registry directory with modules/ and packages/.")]
    string Registry,
    [property: Argument("id", help: "Module id to remove.")]
    string Id,
    [property: Flag("--keep-package", help: "Keep the package archive after removing the entry.")]
    bool KeepPackage = false);

/// <summary>Runs the source tests, native loader check, exact package and command-registry smoke.</summary>
[Payload(typeof(DevTestView))]
[Command("re.dev/dev.test", Summary = "Test a module through the native host",
    Execution = CommandExecution.LongRunning,
    Description =
        "Run `rl module check --tests --load`, pack the exact archive, stage it beside bundled "
        + "modules and the installed fixture, then run the nested launcher's command registry. "
        + "This proves conformance, host journey tests, entry/registration and command composition "
        + "without copying the source into the user profile.",
    Examples = new[]
    {
        "rl dev test ~/src/Acme.Game",
        "rl dev test ~/src/Acme.Game --no-load",
    })]
internal sealed class DevTestCommand(IDevOperations service)
    : ProductCommand<IDevOperations, DevTestInput>(service, "dev.test");

/// <summary>Input for the module development test gate.</summary>
internal sealed record DevTestInput(
    [property: Argument("project", help: "Module source directory.")]
    string Project,
    [property: Flag("--no-load", help: "Skip the native temporary-root loader check.")]
    bool NoLoad = false,
    [property: Flag("--no-fixtures", help: "Do not copy the installed dev fixture module.")]
    bool NoFixtures = false,
    [property: Flag("--install", help: "Install the packed module into the temporary profile.")]
    bool Install = false,
    [property: Flag("--keep", help: "Keep the temporary test root and print its path.")]
    bool Keep = false);

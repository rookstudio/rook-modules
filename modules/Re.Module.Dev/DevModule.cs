using Re.Abi;
using Re.Contracts.Commands;
using Re.Module.Sdk;
using Re.Platform;
using Re.Product;
using Re.Vocab.Core;

[assembly: LauncherModuleContract(ModuleContract.Version)]

namespace Re.Module.Dev;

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
    public void Register(IModuleBuilder builder)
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
            "dev.doctor" => Task.FromResult(Doctor()),
            "dev.run" => RunAsync((DevRunInput)input, ct),
            "dev.audit" => AuditAsync((DevAuditInput)input, ct),
            "dev.gui" => GuiAsync((DevGuiInput)input, ct),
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
            ]);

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
        return new ProductCommandResult(true, values);
    }

    private ProductCommandResult Doctor()
    {
        var port = environment.GetEnvironmentVariable("ROOKD_PORT");
        var isolated = info.ActiveRoot is not null;
        var executable = !string.IsNullOrWhiteSpace(info.Executable);
        var bundle = Directory.Exists(info.BaseDirectory);
        var status = isolated && executable && bundle ? "ok" : "warning";
        var next = isolated
            ? "rl --profile <root> dev environment"
            : "rl --profile <root> dev profile";
        return new ProductCommandResult(
            true,
            [
                new ResultField("Status", status),
                new ResultField("Profile isolated", isolated ? "yes" : "no"),
                new ResultField("Launcher", executable ? info.Executable : "(missing)"),
                new ResultField("Bundle", bundle ? info.BaseDirectory : "(missing)"),
                new ResultField("Port", string.IsNullOrWhiteSpace(port) ? "47654" : port),
                new ResultField("Daemon socket", info.DaemonSocket),
                new ResultField("Next", next),
            ]);
    }
}

internal sealed class DevProductPlugin(IDevOperations operations) : IPlugin
{
    internal static readonly PluginId Id = new("re.product.dev");

    public void Configure(IPluginBuilder builder)
    {
        builder.Export<IDevOperations>(_ => operations);
        builder.AddCommand<DevProfileCommand, DevProfileInput, ProductCommandResult>();
        builder.AddCommand<DevEnvironmentCommand, DevEnvironmentInput, ProductCommandResult>();
        builder.AddCommand<DevDoctorCommand, DevDoctorInput, ProductCommandResult>();
        builder.AddCommand<DevRunCommand, DevRunInput, ProductCommandResult>();
        builder.AddCommand<DevAuditCommand, DevAuditInput, ProductCommandResult>();
        builder.AddCommand<DevGuiCommand, DevGuiInput, ProductCommandResult>();
    }

    public Task ActivateAsync(IActivationContext context, CancellationToken ct) =>
        Task.CompletedTask;

    public Task DeactivateAsync(CancellationToken ct) => Task.CompletedTask;
}

/// <summary>Shows the launcher, profile roots and daemon endpoint the current process uses.</summary>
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
[Command("re.dev/dev.doctor", Summary = "Check the developer profile",
    Description =
        "Report whether the current process is isolated, whether the launcher and bundle resolve, "
        + "and which port/socket a child edge would use. A warning is a fact, not a repair.",
    Examples = new[] { "rl --profile /tmp/rook-dev dev doctor" })]
internal sealed class DevDoctorCommand(IDevOperations service)
    : ProductCommand<IDevOperations, DevDoctorInput>(service, "dev.doctor");

/// <summary>Input for the doctor view.</summary>
internal sealed record DevDoctorInput();

/// <summary>Packs an exact module and runs a nested launcher against a temporary module root.</summary>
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

/// <summary>Input for the nested development run.</summary>
internal sealed record DevRunInput(
    [property: Argument("project", help: "Module directory or .tar.gz package.")]
    string Project,
    [property: Flag("--tests", help: "Run the module test project before packing.")]
    bool Tests = false,
    [property: Flag("--keep", help: "Keep the temporary module root and print its path.")]
    bool Keep = false,
    [property: Passthrough] string[]? Arguments = null);

/// <summary>Runs the native source, package, trust and registry gates plus the static policy.</summary>
[Command("re.dev/dev.audit", Summary = "Audit a module source tree",
    Execution = CommandExecution.LongRunning,
    Description =
        "Run the static source policy, rl module check, pack the exact archive, verify the package "
        + "(optionally loading it), and check a one-entry registry. Tests run by default. "
        + "--publish requires --sign and --trust-key so a publish claim is never unsigned.",
    Examples = new[]
    {
        "rl dev audit ~/src/Acme.Game",
        "rl dev audit ~/src/Acme.Game --load",
        "rl dev audit ~/src/Acme.Game --publish --sign publisher.pem --trust-key publisher-public.pem",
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
    [property: Flag("--publish", help: "Apply the publish policy and require a signed package.")]
    bool Publish = false,
    [property: Option("--sign", help: "Publisher ECDSA P-256 private key for the package.")]
    string? Sign = null,
    [property: Option("--trust-key", help: "Publisher public key for package and registry verification.")]
    string? TrustKey = null,
    [property: Flag("--keep", help: "Keep the temporary audit root and print its path.")]
    bool Keep = false);

/// <summary>Starts the real desktop launcher against the active isolated profile.</summary>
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

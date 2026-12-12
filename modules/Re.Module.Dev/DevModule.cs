using Re.Abi;
using Re.Contracts.Commands;
using Re.Module.Sdk;
using Re.Platform;
using Re.Product;
using Re.Vocab.Core;

[assembly: LauncherModuleContract(ModuleContract.Version)]

namespace Re.Module.Dev;

/// <summary>Optional developer tooling. It only reads host/profile facts; it never installs,
/// launches or mutates a user profile. The module is deliberately separate from the base launcher
/// so a normal installation does not carry developer commands.</summary>
public sealed class DevModule : ILauncherModule
{
    /// <inheritdoc />
    public string Id => "dev";

    /// <inheritdoc />
    public IReadOnlyList<ModuleCommandGroup> Groups =>
    [
        new("dev", "Inspect the isolated developer profile and its launch environment", 40),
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

internal sealed class DevOperations(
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

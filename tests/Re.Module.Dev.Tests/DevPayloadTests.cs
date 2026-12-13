using System.Text.Json;
using System.Text.Json.Serialization;
using FluentAssertions;
using Re.Product;

namespace Re.Module.Dev.Tests;

public sealed class DevPayloadTests
{
    /// <summary>Mirrors <c>RespectAdapter.MachineJson</c>, the options the CLI envelope uses for
    /// <c>--json</c> output.</summary>
    private static readonly JsonSerializerOptions MachineJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
    };

    [Theory]
    [InlineData("audit")]
    [InlineData("watch")]
    [InlineData("bench")]
    [InlineData("inspect")]
    [InlineData("compat")]
    [InlineData("logs")]
    [InlineData("diff")]
    [InlineData("verify")]
    [InlineData("run")]
    [InlineData("test")]
    [InlineData("scenario")]
    [InlineData("doctor")]
    [InlineData("registry.check")]
    [InlineData("registry.add")]
    [InlineData("registry.remove")]
    [InlineData("fixture")]
    [InlineData("fixture.list")]
    [InlineData("gui")]
    public void EveryDeveloperViewSerializesItsPayloadSchemaVersion(string view)
    {
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(View(view), MachineJson));

        document.RootElement.TryGetProperty("payloadSchemaVersion", out var version)
            .Should().BeTrue($"{view} must expose payloadSchemaVersion in --json output");
        version.GetInt32().Should().Be(DevPayload.SchemaVersion);
    }

    [Fact]
    public void TheEnvelopePayloadCarriesTheSchemaVersion()
    {
        var result = new ProductCommandResult(
            true,
            [],
            new DevAuditView(
                "acme.test",
                "1.0.0",
                "draft",
                "source",
                null,
                null,
                "unsigned",
                true,
                [],
                [],
                [],
                string.Empty,
                null,
                null));

        using var document = JsonDocument.Parse(JsonSerializer.Serialize(result, MachineJson));

        document.RootElement
            .GetProperty("payload")
            .GetProperty("payloadSchemaVersion")
            .GetInt32()
            .Should()
            .Be(DevPayload.SchemaVersion);
    }

    private static object View(string name) => name switch
    {
        "audit" => new DevAuditView(
            "acme.test",
            "1.0.0",
            "draft",
            "source",
            null,
            null,
            "unsigned",
            true,
            [],
            [],
            [],
            string.Empty,
            null,
            null),
        "watch" => new DevWatchView(
            "source",
            "test",
            "profile",
            1,
            true,
            false,
            [new DevWatchRun(1, "new", 0, 12.5)]),
        "bench" => new DevBenchView(
            "source",
            1,
            [new DevBenchStageView("check", 1, 10, 10, 10, null),
             new DevBenchStageView("pack", 1, 20, 20, 20, 4096)]),
        "inspect" => new DevInspectView(
            "acme.test",
            "1.0.0",
            "extension",
            "registry",
            "managed",
            "Acme.Test.dll",
            "Acme.Test.Module",
            3,
            [],
            [],
            [],
            [],
            [],
            0,
            "source",
            null,
            null,
            0,
            0,
            false,
            [],
            string.Empty),
        "compat" => new DevCompatView(
            "acme.test",
            "1.0.0",
            3,
            3,
            3,
            3,
            3,
            "in-process",
            "linux",
            "compatible",
            string.Empty,
            []),
        "logs" => new DevLogsView(
            "/run",
            "/run/daemon.log",
            false,
            [],
            "/run/processes",
            [],
            100),
        "diff" => new DevDiffView(
            new DevDiffSide(null, null, "directory", null, null, 0, 0, false),
            new DevDiffSide(null, null, "directory", null, null, 0, 0, false),
            [],
            [],
            [],
            [],
            0,
            0,
            0,
            false,
            false,
            false),
        "verify" => new DevVerifyView("source", null, false, "unsigned", 0, string.Empty, "/root", false),
        "run" => new DevRunView("acme.test", "profile", "/root", false, 0, false, 0, string.Empty, false),
        "test" => new DevTestView(
            "acme.test",
            "source",
            null,
            false,
            false,
            false,
            0,
            false,
            "/root",
            false,
            string.Empty),
        "scenario" => new DevScenarioView(
            "acme.test",
            "profile",
            "/root",
            false,
            0,
            false,
            [new DevScenarioStep(0, "step", "audit", 0, true, [], string.Empty)],
            1,
            0,
            true,
            false),
        "doctor" => new DevDoctorView(
            "ok",
            true,
            true,
            true,
            true,
            "47654",
            true,
            "/run/rookd.sock",
            "available",
            "available",
            "available",
            "absent",
            "none"),
        "registry.check" => new DevRegistryView("/registry", null, false, 0, string.Empty),
        "registry.add" => new DevRegistryAddView(
            "/registry",
            "acme.test",
            "1.0.0",
            "acme.test-1.0.0.zip",
            "sha256",
            "entry.json",
            false),
        "registry.remove" => new DevRegistryRemoveView(
            "/registry",
            "acme.test",
            "entry.json",
            null,
            "missing",
            []),
        "fixture" => new DevFixtureView("fake-game", "dev.fixture", "/root", true),
        "fixture.list" => new DevFixtureListView(null, ["fake-game"], null),
        "gui" => new DevGuiView("/launcher/run.sh", "/root", 47654, "dry-run", 0, string.Empty),
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, "Unknown dev view."),
    };
}

using FluentAssertions;
using Re.GameFamilies.Loaders;
using Re.GameKit;
using Re.Product;

namespace Re.Module.Recipes.Tests;

/// <summary>The diagnostic surface reads the loader family's own log path, bounds the read, redacts
/// credentials and reports only stable codes.</summary>
public sealed class RecipeDiagnosticsTests
{
    [Fact]
    public void SourcesResolveTheBepInExLogUnderTheGameDirectory()
    {
        using var temp = new RecipeCapabilitiesTests.TempRoot();
        var runtime = RecipeCapabilitiesTests.Runtime(temp.Path);
        var pack = runtime.Find("repo")!;
        var game = Path.Combine(temp.Path, "game");
        Directory.CreateDirectory(Path.Combine(game, "BepInEx"));
        var log = Path.Combine(game, "BepInEx", "LogOutput.log");
        File.WriteAllText(log, "[Info   :   BepInEx] started");

        var sources = RecipeDiagnostics.Sources(runtime, pack, game);

        sources.Should().ContainSingle();
        sources[0].Id.Should().Be("loader-log");
        sources[0].Kind.Should().Be(DiagnosticSourceKinds.SessionLog);
        Path.IsPathFullyQualified(sources[0].Path).Should().BeTrue();
        sources[0].Path.Should().Be(Path.GetFullPath(log));
    }

    [Fact]
    public void MelonLoaderDeclaresOnlyItsLatestLog()
    {
        RecipeTestProviders.Families.Require("melonloader.loader").LogPaths.Should()
            .Equal("MelonLoader/Latest.log");
        var runtime = RecipeCapabilitiesTests.Runtime(
            Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("n")));
        var pack = runtime.Find("gorilla-tag")!;
        pack.Loader.Primitive.Should().Be("melonloader.loader");

        using var temp = new RecipeCapabilitiesTests.TempRoot();
        var game = Path.Combine(temp.Path, "game");
        Directory.CreateDirectory(Path.Combine(game, "MelonLoader"));
        File.WriteAllText(Path.Combine(game, "MelonLoader", "Latest.log"), "latest");

        var sources = RecipeDiagnostics.Sources(runtime, pack, game);

        sources.Should().ContainSingle();
        sources[0].Path.Should().EndWith(Path.Combine("MelonLoader", "Latest.log"));
    }

    [Fact]
    public async Task DiagnoseReportsBepInExErrorsAndWarningsWithRedactedEvidence()
    {
        using var temp = new RecipeCapabilitiesTests.TempRoot();
        var runtime = RecipeCapabilitiesTests.Runtime(temp.Path);
        var pack = runtime.Find("repo")!;
        var game = Path.Combine(temp.Path, "game");
        Directory.CreateDirectory(Path.Combine(game, "BepInEx"));
        File.WriteAllLines(Path.Combine(game, "BepInEx", "LogOutput.log"),
        [
            "[Info   :   BepInEx] BepInEx 5.4.23.2",
            "[Warning:   BepInEx] a plugin is deprecated",
            "[Error  : Unity Log] boom Authorization: Bearer abcdefghijklmnop",
        ]);

        var report = await RecipeDiagnostics.DiagnoseAsync(
            runtime,
            pack,
            new DiagnosticRequest(ContentInstanceIds.Single, TailLines: 20),
            game,
            loaderInstalled: true,
            gameInstalled: true);

        report.GameId.Should().Be(pack.EcosystemId);
        report.Sources.Should().ContainSingle();
        var error = report.Findings.Should()
            .ContainSingle(finding => finding.Code == RecipeDiagnostics.ErrorCode).Subject;
        error.Severity.Should().Be(DiagnosticSeverities.Error);
        error.Evidence.Should().ContainSingle();
        error.Evidence[0].Excerpt.Should().Contain("[redacted]");
        error.Evidence[0].Excerpt.Should().NotContain("abcdefghijklmnop");
        report.Findings.Should().ContainSingle(
            finding => finding.Code == RecipeDiagnostics.WarningCode);
    }

    [Fact]
    public async Task DiagnoseReportsAMissingLogAndAnUninstalledLoader()
    {
        using var temp = new RecipeCapabilitiesTests.TempRoot();
        var runtime = RecipeCapabilitiesTests.Runtime(temp.Path);
        var pack = runtime.Find("repo")!;
        var game = Path.Combine(temp.Path, "game");
        Directory.CreateDirectory(game);

        var missing = await RecipeDiagnostics.DiagnoseAsync(
            runtime,
            pack,
            new DiagnosticRequest(ContentInstanceIds.Single),
            game,
            loaderInstalled: true,
            gameInstalled: true);
        missing.Findings.Should().ContainSingle(
            finding => finding.Code == RecipeDiagnostics.MissingCode);

        var uninstalled = await RecipeDiagnostics.DiagnoseAsync(
            runtime,
            pack,
            new DiagnosticRequest(ContentInstanceIds.Single),
            gameDirectory: null,
            loaderInstalled: false,
            gameInstalled: false);
        var finding = uninstalled.Findings.Should()
            .ContainSingle(item => item.Code == RecipeDiagnostics.NotInstalledCode).Subject;
        finding.Next.Should().Be(
            "rl recipe loader install repo --allow-network --allow-write");
    }

    [Fact]
    public async Task AnUnknownInstanceReturnsNoSourcesOrFindings()
    {
        using var temp = new RecipeCapabilitiesTests.TempRoot();
        var runtime = RecipeCapabilitiesTests.Runtime(temp.Path);
        var pack = runtime.Find("repo")!;
        var game = Path.Combine(temp.Path, "game");
        Directory.CreateDirectory(Path.Combine(game, "BepInEx"));
        File.WriteAllText(
            Path.Combine(game, "BepInEx", "LogOutput.log"),
            "[Error  : Unity Log] ignored");

        var report = await RecipeDiagnostics.DiagnoseAsync(
            runtime,
            pack,
            new DiagnosticRequest("other"),
            game,
            loaderInstalled: true,
            gameInstalled: true);

        report.Findings.Should().BeEmpty();
        report.Sources.Should().BeEmpty();
        RecipeDiagnostics.Sources(runtime, pack, game).Should().ContainSingle();
    }

    [Fact]
    public async Task ACanonicalProfileInstanceIsAcceptedAndEchoed()
    {
        using var temp = new RecipeCapabilitiesTests.TempRoot();
        var runtime = RecipeCapabilitiesTests.Runtime(temp.Path);
        var pack = runtime.Find("repo")!;
        runtime.InspectContext(pack).Profiles.Create("shared");
        var game = Path.Combine(temp.Path, "game");
        Directory.CreateDirectory(Path.Combine(game, "BepInEx"));
        File.WriteAllText(
            Path.Combine(game, "BepInEx", "LogOutput.log"),
            "[Error  : Unity Log] boom");

        var report = await RecipeDiagnostics.DiagnoseAsync(
            runtime,
            pack,
            new DiagnosticRequest($"{pack.Id}/shared"),
            game,
            loaderInstalled: true,
            gameInstalled: true);

        report.InstanceId.Should().Be($"{pack.Id}/shared");
        report.Findings.Should().ContainSingle(
            finding => finding.Code == RecipeDiagnostics.ErrorCode);
        var missing = await RecipeDiagnostics.DiagnoseAsync(
            runtime,
            pack,
            new DiagnosticRequest($"{pack.Id}/missing"),
            game,
            loaderInstalled: true,
            gameInstalled: true);
        missing.Findings.Should().BeEmpty();
        missing.Sources.Should().BeEmpty();
    }
}

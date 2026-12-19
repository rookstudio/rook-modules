using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;

namespace Re.Module.Dev.Tests;

public sealed class DevAuditPolicyTests
{
    [Fact]
    public void AValidExternalModuleHasNoHardFailures()
    {
        using var fixture = new ModuleFixture();

        var result = DevAuditPolicy.Evaluate(fixture.Root, publish: false);

        result.Hard.Should().BeEmpty();
        result.ModuleId.Should().Be("acme.test");
    }

    [Fact]
    public void ACleanSignedModuleHasNoWarnings()
    {
        using var fixture = new ModuleFixture();

        var result = DevAuditPolicy.Evaluate(fixture.Root, publish: false, signing: true);

        result.Hard.Should().BeEmpty();
        result.Warnings.Should().BeEmpty();
    }

    [Fact]
    public void MissingManifestIsAHardFailure()
    {
        using var fixture = new ModuleFixture();
        fixture.Delete("module.json");

        var result = DevAuditPolicy.Evaluate(fixture.Root, publish: false);

        result.Hard.Should().Contain(problem => problem.Contains("module.json is missing"));
    }

    [Fact]
    public void MalformedManifestIsAHardFailure()
    {
        using var fixture = new ModuleFixture();
        fixture.Write("module.json", "{");

        var result = DevAuditPolicy.Evaluate(fixture.Root, publish: false);

        result.Hard.Should().Contain(problem => problem.StartsWith("manifest:"));
    }

    [Fact]
    public void NonObjectManifestIsAHardFailure()
    {
        using var fixture = new ModuleFixture();
        fixture.Write("module.json", "[]");

        var result = DevAuditPolicy.Evaluate(fixture.Root, publish: false);

        result.Hard.Should().Contain(problem => problem.Contains("must be an object"));
    }

    [Fact]
    public void SchemaFiveIsValid()
    {
        using var fixture = new ModuleFixture(schemaVersion: 5);

        var result = DevAuditPolicy.Evaluate(fixture.Root, publish: false);

        result.Hard.Should().NotContain(problem => problem.Contains("schemaVersion"));
    }

    [Fact]
    public void InvalidSchemaVersionIsAHardFailure()
    {
        using var fixture = new ModuleFixture(schemaVersion: 4);

        var result = DevAuditPolicy.Evaluate(fixture.Root, publish: false);

        result.Hard.Should().Contain(problem => problem.Contains("schemaVersion must be 5 exactly"));
    }

    [Fact]
    public void SchemaFiveRequiresKeepRangesAndDropOptionalFromTheRegistry()
    {
        using var fixture = new ModuleFixture(
            requires:
            """
            [
              { "id": "acme.core", "range": "^1.2.0" },
              { "id": "acme.optional", "range": "2.0.0", "optional": true }
            ]
            """);

        var snapshot = DevSnapshots.Read(fixture.Root, hashFiles: false);

        snapshot.Manifest.Issues.Should().BeEmpty();
        snapshot.Manifest.Requirements
            .Select(requirement => requirement.Display)
            .Should()
            .Equal("acme.core ^1.2.0", "acme.optional 2.0.0 (optional)");
        DevSnapshots.RegistryRequirements(snapshot.Manifest.Requirements)
            .Select(requirement => requirement.Display)
            .Should()
            .Equal("acme.core ^1.2.0");
    }

    [Fact]
    public void UnsafeModuleIdIsAHardFailure()
    {
        using var fixture = new ModuleFixture(id: "acme test");

        var result = DevAuditPolicy.Evaluate(fixture.Root, publish: false);

        result.Hard.Should().Contain(problem => problem.Contains("id is not a safe module id"));
    }

    [Fact]
    public void NonSemanticVersionIsAHardFailure()
    {
        using var fixture = new ModuleFixture(version: "1.0");

        var result = DevAuditPolicy.Evaluate(fixture.Root, publish: false);

        result.Hard.Should().Contain(problem => problem.Contains("version is not semantic"));
    }

    [Fact]
    public void UnknownKindIsAHardFailure()
    {
        using var fixture = new ModuleFixture(kind: "plugin");

        var result = DevAuditPolicy.Evaluate(fixture.Root, publish: false);

        result.Hard.Should().Contain(problem => problem.Contains("kind must be game or extension"));
    }

    [Fact]
    public void NonRegistryDistributionIsAHardFailure()
    {
        using var fixture = new ModuleFixture(distribution: "local");

        var result = DevAuditPolicy.Evaluate(fixture.Root, publish: false);

        result.Hard.Should().Contain(problem => problem.Contains("distribution must be 'registry'"));
    }

    [Fact]
    public void MissingAssemblyIsAHardFailure()
    {
        using var fixture = new ModuleFixture(assembly: null);

        var result = DevAuditPolicy.Evaluate(fixture.Root, publish: false);

        result.Hard.Should().Contain(problem => problem.Contains("assembly is required"));
    }

    [Fact]
    public void MissingEntryIsAHardFailure()
    {
        using var fixture = new ModuleFixture(entry: null);

        var result = DevAuditPolicy.Evaluate(fixture.Root, publish: false);

        result.Hard.Should().Contain(problem => problem.Contains("entry is required"));
    }

    [Fact]
    public void InvalidMinHostApiIsAHardFailure()
    {
        using var fixture = new ModuleFixture(minHostApi: 0);

        var result = DevAuditPolicy.Evaluate(fixture.Root, publish: false);

        result.Hard.Should().Contain(problem => problem.Contains("minHostApi must be a positive integer"));
    }

    [Fact]
    public void GameWithoutContributesGamesIsAHardFailure()
    {
        using var fixture = new ModuleFixture(kind: "game");

        var result = DevAuditPolicy.Evaluate(fixture.Root, publish: false);

        result.Hard.Should().Contain(problem => problem.Contains("a game must declare contributes.games"));
    }

    [Fact]
    public void ExtensionWithContributesGamesIsAHardFailure()
    {
        using var fixture = new ModuleFixture(contributes: """{"games":["acme.game"]}""");

        var result = DevAuditPolicy.Evaluate(fixture.Root, publish: false);

        result.Hard.Should().Contain(problem => problem.Contains("must not declare contributes.games"));
    }

    [Fact]
    public void MissingTestProjectIsAHardFailure()
    {
        using var fixture = new ModuleFixture();
        fixture.Delete("tests/Acme.Test.Tests.csproj");

        var result = DevAuditPolicy.Evaluate(fixture.Root, publish: false);

        result.Hard.Should().Contain(problem => problem.Contains("no tests/*.csproj"));
    }

    [Fact]
    public void MissingModuleConformanceIsAHardFailure()
    {
        using var fixture = new ModuleFixture();
        fixture.Write("tests/ConformanceTests.cs", "ModuleTestHost.StartAsync();");

        var result = DevAuditPolicy.Evaluate(fixture.Root, publish: false);

        result.Hard.Should().Contain(problem => problem.Contains("no ModuleConformance.Inspect call"));
    }

    [Fact]
    public void MissingHostJourneyWarnsBeforePublish()
    {
        using var fixture = new ModuleFixture();
        fixture.Write("tests/ConformanceTests.cs", "ModuleConformance.Inspect();");

        var result = DevAuditPolicy.Evaluate(fixture.Root, publish: false);

        result.Hard.Should().BeEmpty();
        result.Warnings.Should().Contain(problem => problem.Contains("no host journey"));
    }

    [Fact]
    public void MissingReadmeIsAHardFailure()
    {
        using var fixture = new ModuleFixture();
        fixture.Delete("README.md");

        var result = DevAuditPolicy.Evaluate(fixture.Root, publish: false);

        result.Hard.Should().Contain(problem => problem.Contains("README.md is missing"));
    }

    [Fact]
    public void MissingLicenseWarnsBeforePublish()
    {
        using var fixture = new ModuleFixture();
        fixture.Delete("LICENSE");

        var result = DevAuditPolicy.Evaluate(fixture.Root, publish: false);

        result.Hard.Should().NotContain(problem => problem.Contains("LICENSE"));
        result.Warnings.Should().Contain(problem => problem.Contains("LICENSE is missing"));
    }

    [Fact]
    public void UnsignedSourceWarns()
    {
        using var fixture = new ModuleFixture();

        var result = DevAuditPolicy.Evaluate(fixture.Root, publish: false);

        result.Warnings.Should().Contain(problem => problem.Contains("unsigned source"));
    }

    [Fact]
    public void MissingFrictionRecordWarns()
    {
        using var fixture = new ModuleFixture();
        fixture.Delete("ROOK-FRICTION.md");

        var result = DevAuditPolicy.Evaluate(fixture.Root, publish: false);

        result.Warnings.Should().Contain(problem => problem.Contains("ROOK-FRICTION.md"));
    }

    [Fact]
    public void MissingAgentsGuideWarns()
    {
        using var fixture = new ModuleFixture();
        fixture.Delete("AGENTS.md");

        var result = DevAuditPolicy.Evaluate(fixture.Root, publish: false);

        result.Warnings.Should().Contain(problem => problem.Contains("AGENTS.md"));
    }

    [Fact]
    public void HostProjectReferencesAreHardFailures()
    {
        using var fixture = new ModuleFixture();
        fixture.Write(
            "Acme.Test.csproj",
            "<Project><ItemGroup><ProjectReference Include=\"../rook/src/Re.Host/Re.Host.csproj\" /></ItemGroup></Project>");

        var result = DevAuditPolicy.Evaluate(fixture.Root, publish: false);

        result.Hard.Should().Contain(problem => problem.Contains("references host"));
    }

    [Fact]
    public void AbsoluteUserPathsAndSecretsAreHardFailures()
    {
        using var fixture = new ModuleFixture();
        fixture.Write("Program.cs", "var root = \"/home/alice/private\";");
        fixture.Write("Settings.cs", "const string Password = \"supersecretvalue\";");

        var result = DevAuditPolicy.Evaluate(fixture.Root, publish: false);

        result.Hard.Should().Contain(problem => problem.Contains("absolute user path"));
        result.Hard.Should().Contain(problem => problem.Contains("committed credential"));
    }

    [Fact]
    public void LocalSdkFeedWarns()
    {
        using var fixture = new ModuleFixture();
        fixture.Write(
            "nuget.config",
            "<configuration><packageSources><add key=\"local\" value=\"/home/alice/feed\" /></packageSources></configuration>");

        var result = DevAuditPolicy.Evaluate(fixture.Root, publish: false);

        result.Hard.Should().BeEmpty();
        result.Warnings.Should().Contain(problem => problem.Contains("local SDK feed"));
    }

    [Fact]
    public void SourceLocalProjectReferenceWarns()
    {
        using var fixture = new ModuleFixture();
        fixture.Write(
            "Local.csproj",
            "<Project><PropertyGroup><RestoreSources>/home/alice/feed</RestoreSources></PropertyGroup></Project>");

        var result = DevAuditPolicy.Evaluate(fixture.Root, publish: false);

        result.Hard.Should().NotContain(problem => problem.Contains("absolute user path"));
        result.Warnings.Should().Contain(problem => problem.Contains("source-local project reference"));
    }

    [Fact]
    public void DirectProcessStartWarns()
    {
        using var fixture = new ModuleFixture();
        fixture.Write("Worker.cs", "using System.Diagnostics; Process.Start(\"tool\");");

        var result = DevAuditPolicy.Evaluate(fixture.Root, publish: false);

        result.Hard.Should().BeEmpty();
        result.Warnings.Should().Contain(problem => problem.Contains("starts a process directly"));
    }

    [Fact]
    public void PublishRequiresAHostJourney()
    {
        using var fixture = new ModuleFixture();
        fixture.Write("tests/ConformanceTests.cs", "ModuleConformance.Inspect();");

        var result = DevAuditPolicy.Evaluate(
            fixture.Root, publish: true, requireHostJourney: true);

        result.Hard.Should().Contain(problem => problem.Contains("host journey"));
    }

    [Fact]
    public void PublishRequiresALicense()
    {
        using var fixture = new ModuleFixture();
        File.Delete(Path.Combine(fixture.Root, "LICENSE"));

        var result = DevAuditPolicy.Evaluate(fixture.Root, publish: true);

        result.Hard.Should().Contain(problem => problem.Contains("LICENSE"));
    }

    [Fact]
    public void SigningSuppressesTheUnsignedSourceWarning()
    {
        using var fixture = new ModuleFixture();

        var result = DevAuditPolicy.Evaluate(fixture.Root, publish: true, signing: true);

        result.Warnings.Should().NotContain(problem => problem.Contains("unsigned source"));
    }

    [Fact]
    public void PublishRequiresSchemaFive()
    {
        using var fixture = new ModuleFixture(schemaVersion: 1);

        var result = DevAuditPolicy.Evaluate(fixture.Root, publish: true);

        result.Hard.Should().Contain(problem => problem.Contains("schemaVersion must be 5 exactly"));
    }

    private sealed class ModuleFixture : IDisposable
    {
        public ModuleFixture(
            int schemaVersion = 5,
            string id = "acme.test",
            string version = "1.0.0",
            string kind = "extension",
            string distribution = "registry",
            string? assembly = "Acme.Test.dll",
            string? entry = "Acme.Test.Module",
            int? minHostApi = 5,
            string? contributes = null,
            string? requires = null)
        {
            Root = Path.Combine(Path.GetTempPath(), "rook-dev-test", Guid.NewGuid().ToString("n"));
            Directory.CreateDirectory(Root);
            var manifest = new JsonObject
            {
                ["schemaVersion"] = schemaVersion,
                ["kind"] = kind,
                ["distribution"] = distribution,
                ["version"] = version,
                ["id"] = id,
            };
            if (assembly is not null)
                manifest["assembly"] = assembly;
            if (entry is not null)
                manifest["entry"] = entry;
            if (minHostApi is not null)
                manifest["minHostApi"] = minHostApi.Value;
            if (contributes is not null)
                manifest["contributes"] = JsonNode.Parse(contributes);
            if (requires is not null)
                manifest["requires"] = JsonNode.Parse(requires);
            Write("module.json", manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            Write("README.md", "# Acme\n");
            Write("LICENSE", "MPL-2.0\n");
            Write("ROOK-FRICTION.md", "# Friction\n");
            Write("AGENTS.md", "# Agents\n");
            Write("tests/Acme.Test.Tests.csproj", "<Project />");
            Write("tests/ConformanceTests.cs", "ModuleConformance.Inspect(); ModuleTestHost.StartAsync();");
            Write("Acme.Test.csproj", "<Project />");
        }

        public string Root { get; }

        public void Write(string relative, string content)
        {
            var path = Path.Combine(Root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }

        public void Delete(string relative)
        {
            var path = Path.Combine(Root, relative);
            if (File.Exists(path))
                File.Delete(path);
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }
}

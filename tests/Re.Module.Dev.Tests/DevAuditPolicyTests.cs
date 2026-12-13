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
    public void PublishRequiresSchemaThree()
    {
        using var fixture = new ModuleFixture(schemaVersion: 1);

        var result = DevAuditPolicy.Evaluate(fixture.Root, publish: true);

        result.Hard.Should().Contain(problem => problem.Contains("schemaVersion 3"));
    }

    private sealed class ModuleFixture : IDisposable
    {
        public ModuleFixture(int schemaVersion = 3)
        {
            Root = Path.Combine(Path.GetTempPath(), "rook-dev-test", Guid.NewGuid().ToString("n"));
            Directory.CreateDirectory(Root);
            Write(
                "module.json",
                $$"""
                {
                  "schemaVersion": {{schemaVersion}},
                  "kind": "extension",
                  "distribution": "registry",
                  "version": "1.0.0",
                  "id": "acme.test",
                  "assembly": "Acme.Test.dll",
                  "entry": "Acme.Test.Module",
                  "minHostApi": 3
                }
                """);
            Write("README.md", "# Acme\n");
            Write("LICENSE", "MPL-2.0\n");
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

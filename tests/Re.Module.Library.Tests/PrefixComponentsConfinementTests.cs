using Re.Module.Proton.Compatibility;
using Re.Module.Library.Import;
using Re.Module.Library.Install;
using Re.Module.Library.Local;
using Re.Module.Library.Metadata;
using System.Security.Cryptography;
using System.Text;
using FluentAssertions;

namespace Re.Module.Library.Tests;

/// <summary>Prefix components are written through one confined set per operation, so a linked
/// <c>.rook</c> or destination parent is refused instead of following the link out of the
/// prefix. A normal apply and revert still round-trip with backups.</summary>
public sealed class PrefixComponentsConfinementTests
{
    [Fact]
    public void ApplyAndRevertRoundTripThroughConfinedWrites()
    {
        using var tree = new TempTree();
        var prefix = CreatePrefix(tree.Root);
        var existing = Path.Combine(prefix, "drive_c", "windows", "system32", "d3d11.dll");
        File.WriteAllText(existing, "original");
        var component = CreateComponent(
            tree.Root,
            ("x64", "d3d11.dll", "dxvk"),
            ("x64", "d3d12.dll", "dxvk12"));

        var record = PrefixComponents.Apply(
            PrefixComponents.ReadLayout(prefix),
            component,
            new Dictionary<string, string?>(StringComparer.Ordinal) { ["d3d11"] = null },
            new Dictionary<string, string>(StringComparer.Ordinal) { ["d3d11"] = "n,b" });

        record.Files.Should().HaveCount(2);
        File.ReadAllText(existing).Should().Be("dxvk");
        File.ReadAllText(Path.Combine(
                prefix, "drive_c", "windows", "system32", "d3d12.dll"))
            .Should().Be("dxvk12");
        File.Exists(Manifest(prefix)).Should().BeTrue();
        File.Exists(Path.Combine(prefix, ".rook", "backups", "dxvk", "x64-d3d11.dll"))
            .Should().BeTrue();
        File.Exists(Path.Combine(prefix, ".rook", "backups", "dxvk", "x64-d3d12.dll"))
            .Should().BeFalse();
        PrefixComponents.Records(prefix).Should().ContainSingle(
            item => item.Kind == "dxvk");

        var reverted = PrefixComponents.Revert(prefix, "dxvk");

        reverted.Kind.Should().Be("dxvk");
        File.ReadAllText(existing).Should().Be("original");
        File.Exists(Path.Combine(
                prefix, "drive_c", "windows", "system32", "d3d12.dll"))
            .Should().BeFalse();
        File.Exists(Path.Combine(prefix, ".rook", "backups", "dxvk", "x64-d3d11.dll"))
            .Should().BeFalse();
        File.Exists(Path.Combine(prefix, ".rook", "backups", "dxvk", "x64-d3d12.dll"))
            .Should().BeFalse();
        PrefixComponents.Records(prefix).Should().BeEmpty();
    }

    [Fact]
    public void ApplyRefusesALinkedRookDirectoryAndLeavesTheTargetUntouched()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var tree = new TempTree();
        var prefix = CreatePrefix(tree.Root);
        var outside = Path.Combine(tree.Root, "outside-rook");
        Directory.CreateDirectory(outside);
        Directory.CreateSymbolicLink(Path.Combine(prefix, ".rook"), outside);
        var existing = Path.Combine(
            prefix, "drive_c", "windows", "system32", "d3d11.dll");
        File.WriteAllText(existing, "original");
        var component = CreateComponent(tree.Root, ("x64", "d3d11.dll", "dxvk"));

        var error = FluentActions.Invoking(() => PrefixComponents.Apply(
                PrefixComponents.ReadLayout(prefix),
                component,
                new Dictionary<string, string?>(StringComparer.Ordinal),
                new Dictionary<string, string>(StringComparer.Ordinal)))
            .Should().Throw<ComponentException>().Which;

        error.Code.Should().Be(ComponentErrors.ApplyFailed);
        Directory.EnumerateFileSystemEntries(outside).Should().BeEmpty();
        File.ReadAllText(existing).Should().Be("original");
    }

    [Fact]
    public void ApplyRefusesALinkedDestinationParentAndLeavesTheTargetUntouched()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var tree = new TempTree();
        var prefix = CreatePrefix(tree.Root);
        var system32 = Path.Combine(prefix, "drive_c", "windows", "system32");
        var outside = Path.Combine(tree.Root, "outside-system32");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "d3d11.dll"), "outside");
        Directory.Delete(system32);
        Directory.CreateSymbolicLink(system32, outside);
        var component = CreateComponent(tree.Root, ("x64", "d3d11.dll", "dxvk"));

        var error = FluentActions.Invoking(() => PrefixComponents.Apply(
                PrefixComponents.ReadLayout(prefix),
                component,
                new Dictionary<string, string?>(StringComparer.Ordinal),
                new Dictionary<string, string>(StringComparer.Ordinal)))
            .Should().Throw<ComponentException>().Which;

        error.Code.Should().Be(ComponentErrors.ApplyFailed);
        Directory.EnumerateFileSystemEntries(outside)
            .Select(path => Path.GetFileName(path))
            .Should().BeEquivalentTo("d3d11.dll");
        File.ReadAllText(Path.Combine(outside, "d3d11.dll")).Should().Be("outside");
    }

    [Fact]
    public void RevertKeepsTheManifestWhenAFileCannotBeRemoved()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var tree = new TempTree();
        var prefix = CreatePrefix(tree.Root);
        var component = CreateComponent(tree.Root, ("x64", "d3d12.dll", "dxvk12"));
        PrefixComponents.Apply(
            PrefixComponents.ReadLayout(prefix),
            component,
            new Dictionary<string, string?>(StringComparer.Ordinal),
            new Dictionary<string, string>(StringComparer.Ordinal));

        var destination = Path.Combine(
            prefix, "drive_c", "windows", "system32", "d3d12.dll");
        File.Delete(destination);
        Directory.CreateDirectory(destination);
        File.WriteAllText(Path.Combine(destination, "blocker"), "not empty");

        var error = FluentActions.Invoking(() => PrefixComponents.Revert(prefix, "dxvk"))
            .Should().Throw<ComponentException>().Which;

        error.Code.Should().Be(ComponentErrors.RevertFailed);
        PrefixComponents.Find(prefix, "dxvk").Should().NotBeNull();
        PrefixComponents.Records(prefix).Should().ContainSingle(
            item => item.Kind == "dxvk");
    }

    [Fact]
    public void RollbackRestoresEarlierFilesWhenALaterDestinationFails()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var tree = new TempTree();
        var prefix = CreatePrefix(tree.Root);
        var restored = Path.Combine(
            prefix, "drive_c", "windows", "system32", "d3d11.dll");
        File.WriteAllText(restored, "original");
        var syswow64 = Path.Combine(prefix, "drive_c", "windows", "syswow64");
        var outside = Path.Combine(tree.Root, "outside-syswow64");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "d3d9.dll"), "outside");
        Directory.Delete(syswow64);
        Directory.CreateSymbolicLink(syswow64, outside);
        var component = CreateComponent(
            tree.Root,
            ("x64", "d3d11.dll", "dxvk"),
            ("x86", "d3d9.dll", "dxvk9"));

        var error = FluentActions.Invoking(() => PrefixComponents.Apply(
                PrefixComponents.ReadLayout(prefix),
                component,
                new Dictionary<string, string?>(StringComparer.Ordinal),
                new Dictionary<string, string>(StringComparer.Ordinal)))
            .Should().Throw<ComponentException>().Which;

        error.Code.Should().Be(ComponentErrors.ApplyFailed);
        File.ReadAllText(restored).Should().Be("original");
        File.ReadAllText(Path.Combine(outside, "d3d9.dll")).Should().Be("outside");
    }

    private static string Manifest(string prefix) =>
        Path.Combine(prefix, ".rook", "components.json");

    private static string CreatePrefix(string root)
    {
        var prefix = Path.Combine(root, "prefix");
        Directory.CreateDirectory(Path.Combine(prefix, "drive_c", "windows", "system32"));
        Directory.CreateDirectory(Path.Combine(prefix, "drive_c", "windows", "syswow64"));
        File.WriteAllText(
            Path.Combine(prefix, "system.reg"),
            "WINE REGISTRY Version 2\n#arch=win64\n");
        return prefix;
    }

    private static ManagedComponent CreateComponent(
        string root,
        params (string Arch, string Name, string Content)[] files)
    {
        var componentRoot = Path.Combine(root, "component", "dxvk");
        var entries = new List<ManagedComponentFile>();
        foreach (var (arch, name, content) in files)
        {
            var relative = arch + "/" + name;
            var path = Path.Combine(componentRoot, arch, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var bytes = Encoding.UTF8.GetBytes(content);
            File.WriteAllBytes(path, bytes);
            entries.Add(new ManagedComponentFile(
                arch,
                name,
                relative,
                Convert.ToHexStringLower(SHA256.HashData(bytes)),
                bytes.Length));
        }

        return new ManagedComponent(
            "dxvk-test",
            "dxvk",
            "1.0",
            componentRoot,
            "https://example.invalid/dxvk-test.zip",
            "hash",
            "sha256",
            entries.Sum(entry => entry.Bytes),
            entries,
            DateTimeOffset.UtcNow);
    }

    private sealed class TempTree : IDisposable
    {
        internal string Root { get; } = Path.Combine(
            Path.GetTempPath(),
            "re-library-prefix-confined-tests",
            Guid.NewGuid().ToString("n"));

        internal TempTree() => Directory.CreateDirectory(Root);

        public void Dispose()
        {
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch (Exception exception) when (exception is
                IOException or UnauthorizedAccessException)
            {
                // Best effort; a leftover temporary directory is harmless.
            }
        }
    }
}

using System.Text.Json;
using System.Text.RegularExpressions;

namespace Re.Module.Dev;

internal sealed record DevPolicyResult(
    IReadOnlyList<string> Hard,
    IReadOnlyList<string> Warnings,
    string? ModuleId,
    string? Version);

/// <summary>Static source policy for an external module. Native <c>rl module check</c> reads the
/// manifest and assembly; this catches the source-tree slop that only exists before packaging:
/// missing conformance, host-internal references, committed machine paths and credentials.</summary>
internal static partial class DevAuditPolicy
{
    private static readonly HashSet<string> SkipDirectories = new(StringComparer.Ordinal)
    {
        "bin", "obj", ".git", "artifacts", "node_modules", ".vs",
    };

    private static readonly HashSet<string> SkipExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".dll", ".pdb", ".png", ".jpg", ".jpeg", ".ico", ".zip", ".gz",
    };

    private static readonly string[] ForbiddenReferences =
    [
        "Re.Cli", "Re.Host", "Re.Modules", "Re.Application", "Re.Product",
        "Re.Platform.Local", "Re.Kernel",
    ];

    public static DevPolicyResult Evaluate(
        string root,
        bool publish,
        bool requireHostJourney = false,
        bool signing = false)
    {
        root = Path.GetFullPath(root);
        var hard = new List<string>();
        var warnings = new List<string>();
        var manifestPath = Path.Combine(root, "module.json");
        if (!File.Exists(manifestPath))
        {
            hard.Add("manifest: module.json is missing");
            return new DevPolicyResult(hard, warnings, null, null);
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(File.ReadAllText(manifestPath));
        }
        catch (Exception exception) when (exception is IOException or JsonException)
        {
            hard.Add($"manifest: {exception.Message}");
            return new DevPolicyResult(hard, warnings, null, null);
        }

        using (document)
        {
            var manifest = document.RootElement;
            if (manifest.ValueKind != JsonValueKind.Object)
            {
                hard.Add("manifest: module.json must be an object");
                return new DevPolicyResult(hard, warnings, null, null);
            }

            var schema = Integer(manifest, "schemaVersion");
            if (schema is null or < 1 or > 4)
                hard.Add("manifest: schemaVersion must be 1, 2, 3 or 4");
            else if (publish && schema < 3)
                hard.Add("manifest: schemaVersion 3 is required for a publish package");

            var id = Text(manifest, "id");
            if (id is null || !SafeId().IsMatch(id))
                hard.Add("manifest: id is not a safe module id");
            var version = Text(manifest, "version");
            if (version is null || !SemVer().IsMatch(version))
                hard.Add("manifest: version is not semantic");
            var kind = Text(manifest, "kind");
            if (kind is not ("game" or "extension"))
                hard.Add("manifest: kind must be game or extension");
            if (Text(manifest, "distribution") != "registry")
                hard.Add("manifest: distribution must be 'registry' for an external module");
            if (string.IsNullOrWhiteSpace(Text(manifest, "assembly")))
                hard.Add("manifest: assembly is required");
            if (string.IsNullOrWhiteSpace(Text(manifest, "entry")))
                hard.Add("manifest: entry is required");
            var minimum = Integer(manifest, "minHostApi");
            if (minimum is null or < 1)
                hard.Add("manifest: minHostApi must be a positive integer");
            if (kind == "game")
            {
                var games = manifest.TryGetProperty("contributes", out var contributes)
                    && contributes.ValueKind == JsonValueKind.Object
                    && contributes.TryGetProperty("games", out var value)
                    && value.ValueKind == JsonValueKind.Array
                    && value.GetArrayLength() > 0;
                if (!games)
                    hard.Add("manifest: a game must declare contributes.games");
            }
            if (kind == "extension"
                && manifest.TryGetProperty("contributes", out var extensionContributes)
                && extensionContributes.ValueKind == JsonValueKind.Object
                && extensionContributes.TryGetProperty("games", out var extensionGames)
                && extensionGames.ValueKind == JsonValueKind.Array
                && extensionGames.GetArrayLength() > 0)
            {
                hard.Add("manifest: an extension must not declare contributes.games");
            }
            if (!signing && string.IsNullOrWhiteSpace(Text(manifest, "signature")))
            {
                warnings.Add("manifest: unsigned source; rl module pack --key is required for a registry release");
            }

            var tests = Path.Combine(root, "tests");
            var testProjects = Directory.Exists(tests)
                ? Directory.EnumerateFiles(tests, "*.csproj", SearchOption.AllDirectories)
                    .OrderBy(path => path, StringComparer.Ordinal)
                    .ToArray()
                : [];
            if (testProjects.Length == 0)
            {
                hard.Add("tests: no tests/*.csproj; conformance is not optional");
            }
            else
            {
                var testSource = string.Join(
                    "\n",
                    TextFiles(tests).Where(file => file.Path.EndsWith(".cs", StringComparison.Ordinal))
                        .Select(file => file.Content));
                if (!testSource.Contains("ModuleConformance", StringComparison.Ordinal))
                    hard.Add("tests: no ModuleConformance.Inspect call");
                if (!testSource.Contains("ModuleTestHost", StringComparison.Ordinal))
                {
                    if (requireHostJourney)
                        hard.Add("tests: no host journey (ModuleTestHost)");
                    else
                        warnings.Add("tests: no host journey (ModuleTestHost)");
                }
            }

            if (!File.Exists(Path.Combine(root, "README.md")))
                hard.Add("docs: README.md is missing");
            if (!File.Exists(Path.Combine(root, "LICENSE")))
            {
                if (publish)
                    hard.Add("docs: LICENSE is missing");
                else
                    warnings.Add("docs: LICENSE is missing");
            }
            if (!File.Exists(Path.Combine(root, "ROOK-FRICTION.md")))
                warnings.Add("docs: ROOK-FRICTION.md is missing; record a missing seam instead of copying one");
            if (!File.Exists(Path.Combine(root, "AGENTS.md")))
                warnings.Add("docs: AGENTS.md is missing; agents lose the module contract");

            foreach (var project in Directory.EnumerateFiles(root, "*.csproj", SearchOption.AllDirectories))
            {
                if (IsSkipped(project, root))
                    continue;
                // Test projects are not packaged. They legitimately reference the host to run
                // ModuleTestHost; the module project is the artifact whose references are gated.
                if (Path.GetFileName(project).EndsWith(
                        ".Tests.csproj", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                var content = File.ReadAllText(project);
                foreach (var name in ForbiddenReferences)
                {
                    if (Regex.IsMatch(
                            content,
                            $"(ProjectReference|PackageReference)[^>]*Include=\"[^\"]*{Regex.Escape(name)}",
                            RegexOptions.CultureInvariant))
                    {
                        hard.Add($"project: {Relative(project, root)} references host assembly {name}");
                    }
                    if (Regex.IsMatch(
                            content,
                            $"Include=\"[^\"]*{Regex.Escape(name)}\\.csproj\"",
                            RegexOptions.CultureInvariant))
                    {
                        hard.Add($"project: {Relative(project, root)} references host project {name}");
                    }
                }
            }

            foreach (var file in TextFiles(root))
            {
                var relative = Relative(file.Path, root);
                if (AbsoluteHome().IsMatch(file.Content))
                {
                    if (file.Path.EndsWith("nuget.config", StringComparison.Ordinal))
                    {
                        warnings.Add($"path: {relative} points at a local SDK feed; replace it before a public source release");
                    }
                    else if (file.Path.EndsWith(".csproj", StringComparison.Ordinal) && !publish)
                    {
                        warnings.Add($"path: {relative} uses a source-local project reference; publish with --sdk-feed");
                    }
                    else
                    {
                        hard.Add($"path: {relative} contains an absolute user path");
                    }
                }
                if (Secret().IsMatch(file.Content))
                    hard.Add($"secret: {relative} looks like a committed credential");
                if (file.Path.EndsWith(".cs", StringComparison.Ordinal)
                    && file.Content.Contains("Process.Start", StringComparison.Ordinal))
                {
                    warnings.Add($"seam: {relative} starts a process directly; use the host process seam");
                }
            }

            return new DevPolicyResult(hard, warnings, id, version);
        }
    }

    private static IEnumerable<(string Path, string Content)> TextFiles(string root)
    {
        foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                     .OrderBy(value => value, StringComparer.Ordinal))
        {
            if (IsSkipped(path, root))
                continue;
            if (SkipExtensions.Contains(Path.GetExtension(path)))
                continue;
            FileInfo info;
            try
            {
                info = new FileInfo(path);
                if (info.Length > 512 * 1024)
                    continue;
            }
            catch (IOException)
            {
                continue;
            }
            string content;
            try
            {
                content = File.ReadAllText(path);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            yield return (path, content);
        }
    }

    private static bool IsSkipped(string path, string root)
    {
        var relative = Path.GetRelativePath(root, path);
        return relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Any(part => SkipDirectories.Contains(part));
    }

    private static string Relative(string path, string root) =>
        Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static int? Integer(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt32(out var number)
            ? number
            : null;

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9_.-]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeId();

    [GeneratedRegex(
        "^[0-9]+\\.[0-9]+\\.[0-9]+(?:-[0-9A-Za-z.-]+)?(?:\\+[0-9A-Za-z.-]+)?$",
        RegexOptions.CultureInvariant)]
    private static partial Regex SemVer();

    [GeneratedRegex(
        "(/home/[A-Za-z0-9._-]+/|/Users/[A-Za-z0-9._-]+/|[A-Za-z]:\\\\\\\\Users\\\\\\\\)",
        RegexOptions.CultureInvariant)]
    private static partial Regex AbsoluteHome();

    [GeneratedRegex(
        "(?i)\\b(api[_-]?key|client[_-]?secret|private[_-]?key|access[_-]?token|password)\\b"
        + "\\s*[:=]\\s*[\"'][^\"']{12,}[\"']",
        RegexOptions.CultureInvariant)]
    private static partial Regex Secret();
}

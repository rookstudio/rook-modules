using System.IO.Compression;
using System.Text;

namespace Re.GameFamilies.Loaders.Tests;

/// <summary>A temporary directory removed when the test finishes.</summary>
internal sealed class TempDirectory : IDisposable
{
    internal TempDirectory()
    {
        Path = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "bepinex-family-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    internal string Path { get; }

    internal string Combine(params string[] parts)
    {
        var current = Path;
        foreach (var part in parts)
            current = System.IO.Path.Combine(current, part);
        return current;
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Path))
                Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
            // A leftover temporary directory is harmless.
        }
        catch (UnauthorizedAccessException)
        {
            // A leftover temporary directory is harmless.
        }
    }
}

internal static class TestArchives
{
    internal static byte[] Zip(params (string Path, string Text)[] files) =>
        ZipBytes(files
            .Select(file => (file.Path, Encoding.UTF8.GetBytes(file.Text)))
            .ToArray());

    internal static byte[] ZipBytes(params (string Path, byte[] Content)[] files)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, content) in files)
            {
                var entry = zip.CreateEntry(path);
                using var output = entry.Open();
                output.Write(content);
            }
        }
        return stream.ToArray();
    }
}

internal sealed class FakeProfileLinker : IProfileLinker
{
    private readonly Dictionary<string, string> _links = new(StringComparer.Ordinal);

    internal IReadOnlyDictionary<string, string> Links => _links;

    public bool IsLink(string path) => _links.ContainsKey(path);

    public string? LinkTarget(string path) =>
        _links.TryGetValue(path, out var target) ? target : null;

    public void CreateLink(string root, string linkPath, string targetPath) =>
        _links[linkPath] = targetPath;

    public void RemoveLink(string root, string linkPath) => _links.Remove(linkPath);
}

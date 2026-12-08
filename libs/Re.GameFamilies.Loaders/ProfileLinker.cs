using System.Diagnostics;

namespace Re.GameFamilies.Loaders;

/// <summary>The directory-link boundary. Linux and macOS use symbolic links; Windows uses a
/// junction created by <c>cmd /c mklink /J</c> with an argument list, never a shell string.</summary>
public interface IProfileLinker
{
    /// <summary>Whether the path itself is a link or junction.</summary>
    /// <param name="path">The path to test.</param>
    /// <returns>True when the path is a link.</returns>
    bool IsLink(string path);

    /// <summary>The link target resolved to an absolute path, or null.</summary>
    /// <param name="path">The link to resolve.</param>
    /// <returns>The absolute target, or null when the path is not a link.</returns>
    string? LinkTarget(string path);

    /// <summary>Creates a directory link at <paramref name="linkPath"/>.</summary>
    /// <param name="linkPath">Where the link is created.</param>
    /// <param name="targetPath">The directory the link points at.</param>
    void CreateLink(string linkPath, string targetPath);

    /// <summary>Removes the link, never the target.</summary>
    /// <param name="linkPath">The link to remove.</param>
    void RemoveLink(string linkPath);
}

/// <summary>The platform linker used by profile activation.</summary>
public sealed class ProfileLinker : IProfileLinker
{
    /// <inheritdoc />
    public bool IsLink(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path))
            return false;
        return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0
            || new DirectoryInfo(path).LinkTarget is not null;
    }

    /// <inheritdoc />
    public string? LinkTarget(string path)
    {
        var target = new DirectoryInfo(path).LinkTarget;
        if (string.IsNullOrWhiteSpace(target))
            return null;
        return Path.GetFullPath(
            Path.IsPathRooted(target)
                ? target
                : Path.Combine(Path.GetDirectoryName(path)!, target));
    }

    /// <inheritdoc />
    public void CreateLink(string linkPath, string targetPath)
    {
        if (OperatingSystem.IsWindows())
        {
            var start = new ProcessStartInfo("cmd")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            start.ArgumentList.Add("/c");
            start.ArgumentList.Add("mklink");
            start.ArgumentList.Add("/J");
            start.ArgumentList.Add(linkPath);
            start.ArgumentList.Add(targetPath);
            using var process = Process.Start(start)
                ?? throw new InvalidOperationException(
                    "Could not start cmd to create a junction.");
            var error = process.StandardError.ReadToEnd();
            process.WaitForExit();
            if (process.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    $"Could not create a junction at '{linkPath}': {error.Trim()}");
            }
            return;
        }
        Directory.CreateSymbolicLink(linkPath, targetPath);
    }

    /// <inheritdoc />
    public void RemoveLink(string linkPath)
    {
        if (OperatingSystem.IsWindows() && Directory.Exists(linkPath))
        {
            Directory.Delete(linkPath);
            return;
        }
        if (File.Exists(linkPath) || Directory.Exists(linkPath))
            File.Delete(linkPath);
    }
}

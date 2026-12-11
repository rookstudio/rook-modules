using System.Security.Cryptography;
using System.Text;

namespace Re.Module.Library.Install;

/// <summary>An exclusive cross-process lease for one install root. Run, repair and uninstall must
/// not interleave: one process cannot delete the manifest while another is still writing the
/// tree. The lock lives in the temporary directory, never in the install root, so it cannot be
/// mistaken for game data or removed by uninstall.</summary>
internal sealed class LibraryInstallLease : IDisposable
{
    private readonly FileStream _stream;

    private LibraryInstallLease(FileStream stream) => _stream = stream;

    internal static LibraryInstallLease Acquire(string root, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var full = Path.GetFullPath(root);
        var name = Convert.ToHexStringLower(
            SHA256.HashData(Encoding.UTF8.GetBytes(full))) + ".lock";
        var directory = Path.Combine(Path.GetTempPath(), "rook-library-install-locks");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, name);
        try
        {
            return new LibraryInstallLease(
                new FileStream(
                    path,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    bufferSize: 1,
                    FileOptions.None));
        }
        catch (IOException exception)
        {
            throw new InstallerException(
                InstallerErrors.Busy,
                $"Another install operation is running for {full}: {exception.Message}");
        }
    }

    /// <inheritdoc />
    public void Dispose() => _stream.Dispose();
}

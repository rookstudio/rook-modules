using System.Diagnostics;
using Re.GameKit;

namespace Re.Module.Library.Runtime;

public static class ArchiveExtractor
{
    private static ReadOnlySpan<byte> XzMagic => [0xFD, 0x37, 0x7A, 0x58, 0x5A, 0x00];

    private static ReadOnlySpan<byte> ZstdMagic => [0x28, 0xB5, 0x2F, 0xFD];

    private static ReadOnlySpan<byte> SevenZipMagic => [0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C];

    private static ReadOnlySpan<byte> RarMagic => [0x52, 0x61, 0x72, 0x21, 0x1A, 0x07];

    private static readonly ArchiveLimits TarLimits = new()
    {
        MaxEntries = 100_000,
        MaxEntryBytes = 2L * 1024 * 1024 * 1024,
        MaxTotalBytes = 8L * 1024 * 1024 * 1024,
        RejectLinks = false,
        AllowRelativeLinks = true,
    };

    public static async Task ExtractAsync(
        string archive,
        string destination,
        CancellationToken ct)
    {
        try
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
            var parent = Path.GetDirectoryName(full);
            var root = parent ?? full;
            var relative = parent is null ? "." : Path.GetFileName(full);
            await ExtractAsync(archive, root, relative, ct).ConfigureAwait(false);
        }
        catch (PathSafetyException exception)
        {
            throw Invalid(exception.Message);
        }
    }

    public static async Task ExtractAsync(
        string archive,
        string root,
        string relativeDestination,
        CancellationToken ct)
    {
        RejectUnsupportedContainer(archive);
        var decompressor = DecompressorFor(archive);
        if (decompressor is null)
        {
            await ExtractTarAsync(
                    archive, root, relativeDestination, LimitsFor(archive), ct)
                .ConfigureAwait(false);
            return;
        }

        var temporary = Path.Combine(
            Path.GetTempPath(),
            ".rook-" + Guid.NewGuid().ToString("n") + ".tar");
        try
        {
            await DecompressAsync(decompressor, archive, temporary, ct).ConfigureAwait(false);
            await ExtractTarAsync(temporary, root, relativeDestination, TarLimits, ct)
                .ConfigureAwait(false);
        }
        finally
        {
            TryDeleteTemporary(temporary);
        }
    }

    private static async Task ExtractTarAsync(
        string archive,
        string root,
        string relativeDestination,
        ArchiveLimits limits,
        CancellationToken ct)
    {
        try
        {
            await Archives.ExtractAsync(archive, root, relativeDestination, limits, ct: ct)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is ArchiveLimitException
            or InvalidDataException or NotSupportedException
            or FormatException or EndOfStreamException)
        {
            throw Invalid(exception.Message);
        }
    }

    private static ArchiveLimits LimitsFor(string archive)
    {
        Span<byte> header = stackalloc byte[4];
        using var stream = File.OpenRead(archive);
        var read = stream.Read(header);
        var prefix = header[..read];
        var zip = prefix.Length >= 4
            && prefix[0] == 0x50
            && prefix[1] == 0x4B
            && prefix[2] is 0x03 or 0x05 or 0x07 or 0x01
            && prefix[3] is 0x04 or 0x06 or 0x08 or 0x02;
        return zip ? new ArchiveLimits() : TarLimits;
    }

    private static string? DecompressorFor(string archive)
    {
        Span<byte> header = stackalloc byte[6];
        using var stream = File.OpenRead(archive);
        var read = stream.Read(header);
        var prefix = header[..read];
        return prefix.StartsWith(XzMagic)
            ? "xz"
            : prefix.StartsWith(ZstdMagic)
                ? "zstd"
                : null;
    }

    private static void RejectUnsupportedContainer(string archive)
    {
        Span<byte> header = stackalloc byte[6];
        using var stream = File.OpenRead(archive);
        var read = stream.Read(header);
        var prefix = header[..read];
        if (prefix.StartsWith(SevenZipMagic) || prefix.StartsWith(RarMagic))
        {
            throw Invalid(
                "The archive format is not supported; use a zip, tar, xz or zstd archive.");
        }
    }

    private static async Task DecompressAsync(
        string program,
        string archive,
        string destination,
        CancellationToken ct)
    {
        await using var output = new FileStream(
            destination,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            64 * 1024,
            FileOptions.Asynchronous);
        Process process;
        try
        {
            var start = new ProcessStartInfo(program)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            start.ArgumentList.Add("-dc");
            start.ArgumentList.Add(archive);
            process = Process.Start(start)
                ?? throw Invalid($"'{program}' could not be started for '{archive}'.");
        }
        catch (System.ComponentModel.Win32Exception exception)
        {
            throw Invalid($"'{program}' is not available: {exception.Message}");
        }

        using (process)
        {
            try
            {
                var error = process.StandardError.ReadToEndAsync(ct);
                await process.StandardOutput.BaseStream.CopyToAsync(output, ct)
                    .ConfigureAwait(false);
                await output.FlushAsync(ct).ConfigureAwait(false);
                await process.WaitForExitAsync(ct).ConfigureAwait(false);
                var diagnostics = await error.ConfigureAwait(false);
                if (process.ExitCode != 0)
                {
                    throw Invalid(
                        $"'{program}' exited with {process.ExitCode}: {diagnostics.Trim()}");
                }
            }
            catch
            {
                TryKill(process);
                throw;
            }
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (Exception exception) when (exception is InvalidOperationException
            or System.ComponentModel.Win32Exception or NotSupportedException
            or AggregateException)
        {
            // The original cancellation is the useful diagnostic.
        }
    }

    private static void TryDeleteTemporary(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Best effort: a leftover temp file must not mask the extraction result.
        }
    }

    private static ArchiveFailure Invalid(string message) =>
        new(ArchiveFailureCodes.Invalid, message);
}

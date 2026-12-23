namespace Re.Module.Proton;

/// <summary>Consumes a verified download once its content has been installed or cached. The
/// downloaded archive is removed best-effort so a transient lock cannot mask a successful
/// operation; a failed operation never calls this and keeps the archive for a retry.</summary>
internal static class DownloadedArchive
{
    /// <summary>Captures the downloaded archive's byte length for the returned record and then
    /// removes the cached file.</summary>
    internal static long Complete(string path)
    {
        var length = new FileInfo(path).Length;
        TryDelete(path);
        return length;
    }

    internal static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Best effort; a later cache clean removes an archive that stayed locked.
        }
    }
}

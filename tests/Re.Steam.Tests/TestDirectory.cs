namespace Re.Steam.Tests;

/// <summary>Recursive temp-directory removal that survives Windows file semantics: a content blob
/// may carry the read-only attribute, and an assembly the loader has not finished releasing still
/// refuses deletion for a moment. Unix deletes both regardless; Windows does not.</summary>
internal static class TestDirectory
{
    private const int Attempts = 40;
    private const int DelayMilliseconds = 25;

    /// <summary>Deletes a directory (or a file) and retries while Windows still refuses. A path
    /// that remains locked is renamed aside so the test's own result is never replaced by cleanup
    /// noise; the OS temp cleaner owns the leftover.</summary>
    public static void Delete(string path)
    {
        if (!Directory.Exists(path))
        {
            DeleteFile(path);
            return;
        }

        Exception? last = null;
        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            try
            {
                ClearReadOnly(path);
                Directory.Delete(path, recursive: true);
                return;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                last = exception;
                Thread.Sleep(DelayMilliseconds);
            }
        }

        // A loaded assembly cannot be deleted on Windows but can be renamed. Moving the tree out of
        // the test's path proves cleanup attempted without masking the test result.
        var stale = path + ".stale-" + Guid.NewGuid().ToString("N");
        try
        {
            Directory.Move(path, stale);
            Directory.Delete(stale, recursive: true);
            return;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            last = exception;
        }

        _ = last;
    }

    /// <summary>Deletes a file when present, clearing a read-only attribute first.</summary>
    public static void DeleteFile(string path)
    {
        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            try
            {
                if (!File.Exists(path))
                    return;
                File.SetAttributes(path, FileAttributes.Normal);
                File.Delete(path);
                return;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(DelayMilliseconds);
            }
        }
    }

    /// <summary>Clears attributes that block deletion, walking every entry first.</summary>
    public static void ClearReadOnly(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.SetAttributes(path, FileAttributes.Normal);
                return;
            }

            if (!Directory.Exists(path))
                return;

            foreach (var entry in Directory.EnumerateFileSystemEntries(
                path, "*", SearchOption.AllDirectories))
            {
                try
                {
                    var attributes = File.GetAttributes(entry);
                    if ((attributes & FileAttributes.Directory) != 0)
                    {
                        // Normal is a file attribute; directories keep their Directory bit and
                        // only lose the flags that block deletion.
                        var cleared = attributes & ~(FileAttributes.ReadOnly
                            | FileAttributes.Hidden | FileAttributes.System);
                        if (cleared != attributes)
                            File.SetAttributes(entry, cleared);
                    }
                    else if (attributes != FileAttributes.Normal)
                    {
                        File.SetAttributes(entry, FileAttributes.Normal);
                    }
                }
                catch (Exception exception) when (
                    exception is IOException or UnauthorizedAccessException)
                {
                    // A vanished or already-releasable entry is fine; the delete retries below.
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Enumeration itself can race a concurrent delete; the caller's retry loop owns it.
        }
    }
}

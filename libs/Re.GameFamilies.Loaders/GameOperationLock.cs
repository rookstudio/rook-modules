using System.Collections.Concurrent;
using System.Diagnostics;

namespace Re.GameFamilies.Loaders;

/// <summary>An exclusive lease for one game's loader state. Inspect-recovery, install and remove
/// must not interleave across tasks or processes: one operation cannot delete another's staging
/// directory, overwrite its transaction marker or remove the manifest mid-install. The claim is
/// the open <see cref="FileShare.None"/> handle, so a crashed process releases it automatically;
/// the lock file itself is left in place because unlinking it would let two processes lock
/// different inodes.</summary>
internal sealed class GameOperationLock : IDisposable
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> LocalGates =
        new(StringComparer.Ordinal);

    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(25);

    private readonly SemaphoreSlim _gate;
    private readonly FileStream _stream;
    private int _disposed;

    private GameOperationLock(SemaphoreSlim gate, FileStream stream)
    {
        _gate = gate;
        _stream = stream;
    }

    internal static GameOperationLock Acquire(string path) => Acquire(path, DefaultTimeout);

    internal static GameOperationLock Acquire(string path, TimeSpan timeout)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var full = Path.GetFullPath(path);
        var gate = LocalGates.GetOrAdd(full, _ => new SemaphoreSlim(1, 1));
        if (!gate.Wait(timeout))
            throw Busy(full);
        try
        {
            return new GameOperationLock(gate, OpenExclusive(full, timeout));
        }
        catch
        {
            gate.Release();
            throw;
        }
    }

    internal static async Task<GameOperationLock> AcquireAsync(
        string path,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var full = Path.GetFullPath(path);
        var gate = LocalGates.GetOrAdd(full, _ => new SemaphoreSlim(1, 1));
        if (!await gate.WaitAsync(DefaultTimeout, ct).ConfigureAwait(false))
            throw Busy(full);
        try
        {
            return new GameOperationLock(
                gate,
                await OpenExclusiveAsync(full, ct).ConfigureAwait(false));
        }
        catch
        {
            gate.Release();
            throw;
        }
    }

    private static FileStream OpenExclusive(string full, TimeSpan timeout)
    {
        var started = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                return new FileStream(
                    full,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    bufferSize: 1,
                    FileOptions.None);
            }
            catch (IOException) when (started.Elapsed < timeout)
            {
                Thread.Sleep(RetryDelay);
            }
            catch (IOException exception)
            {
                throw Busy(full, exception);
            }
        }
    }

    private static async Task<FileStream> OpenExclusiveAsync(string full, CancellationToken ct)
    {
        var started = Stopwatch.StartNew();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                return new FileStream(
                    full,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    bufferSize: 1,
                    FileOptions.None);
            }
            catch (IOException) when (started.Elapsed < DefaultTimeout)
            {
                await Task.Delay(RetryDelay, ct).ConfigureAwait(false);
            }
            catch (IOException exception)
            {
                throw Busy(full, exception);
            }
        }
    }

    private static InvalidOperationException Busy(string path, Exception? inner = null) =>
        new(
            $"Another loader operation holds '{path}'.",
            inner);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _stream.Dispose();
        _gate.Release();
    }
}

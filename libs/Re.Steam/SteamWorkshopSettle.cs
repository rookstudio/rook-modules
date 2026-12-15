namespace Re.Steam;

/// <summary>Waits for one Steam Workshop item to stop changing. Steam gives no completion signal
/// for <c>workshop_download_item</c>: the item directory appears and then grows, and the only
/// portable evidence is two consecutive fingerprints that agree. The caller decides what a
/// fingerprint is and when the item is complete; this owns the polling contract so two games cannot
/// disagree about what "settled" means.</summary>
public static class SteamWorkshopSettle
{
    /// <summary>The poll interval every caller shares, so a download is not sampled faster by one
    /// game than another.</summary>
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromMilliseconds(500);

    /// <summary>Polls <paramref name="sample"/> until two consecutive non-null values are equal and
    /// returns that value. A null sample means "not observable yet" and restarts the count.
    /// <paramref name="onWaiting"/> runs before every poll after the first, which is where a caller
    /// reports progress.</summary>
    /// <exception cref="TimeoutException">The deadline passed before the item settled.</exception>
    public static async Task<T> WaitForStableAsync<T>(
        Func<T?> sample,
        TimeSpan timeout,
        string timeoutMessage,
        Action? onWaiting = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        TimeSpan? interval = null,
        CancellationToken ct = default)
        where T : struct
    {
        ArgumentNullException.ThrowIfNull(sample);
        ArgumentException.ThrowIfNullOrWhiteSpace(timeoutMessage);
        if (timeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(timeout));

        var wait = delay ?? ((span, token) => Task.Delay(span, token));
        var poll = interval ?? DefaultInterval;
        if (poll <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(interval));

        var deadline = DateTimeOffset.UtcNow + timeout;
        T? previous = null;
        while (DateTimeOffset.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            var current = sample();
            if (current is { } value && previous is { } prior
                && EqualityComparer<T>.Default.Equals(value, prior))
            {
                return value;
            }

            previous = current;
            onWaiting?.Invoke();
            await wait(poll, ct).ConfigureAwait(false);
        }

        throw new TimeoutException(timeoutMessage);
    }
}

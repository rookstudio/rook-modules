using System.Diagnostics;
using System.Text;

namespace Re.Module.Dev;

/// <summary>One bounded child-process run. The dev module never starts a second loader when it can
/// delegate to the real launcher; this type only carries the result of that delegation.</summary>
internal sealed record DevProcessResult(int ExitCode, string Output, bool TimedOut)
{
    public bool Succeeded => ExitCode == 0 && !TimedOut;
}

internal static class DevProcess
{
    private const int OutputLimit = 4 * 1024 * 1024;

    public static async Task<DevProcessResult> RunAsync(
        string file,
        IReadOnlyList<string> arguments,
        string? workingDirectory,
        IReadOnlyDictionary<string, string?>? environment,
        TimeSpan timeout,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(file);
        ArgumentNullException.ThrowIfNull(arguments);

        var start = new ProcessStartInfo
        {
            FileName = file,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        if (!string.IsNullOrWhiteSpace(workingDirectory))
            start.WorkingDirectory = workingDirectory;
        if (environment is not null)
        {
            foreach (var (key, value) in environment)
            {
                if (value is null)
                    start.Environment.Remove(key);
                else
                    start.Environment[key] = value;
            }
        }

        using var process = new Process { StartInfo = start };
        try
        {
            if (!process.Start())
                return new DevProcessResult(-1, $"Could not start '{file}'.", false);
        }
        catch (Exception exception) when (
            exception is System.ComponentModel.Win32Exception
                or InvalidOperationException
                or PlatformNotSupportedException)
        {
            return new DevProcessResult(-1, exception.Message, false);
        }

        var stdout = process.StandardOutput.ReadToEndAsync(ct);
        var stderr = process.StandardError.ReadToEndAsync(ct);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (timeout > TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan)
            deadline.CancelAfter(timeout);

        var timedOut = false;
        try
        {
            await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            ct.ThrowIfCancellationRequested();
            timedOut = true;
        }

        string output;
        try
        {
            output = await stdout.ConfigureAwait(false)
                + await stderr.ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException)
        {
            output = exception.Message;
        }

        var exit = process.HasExited ? process.ExitCode : -1;
        if (timedOut)
            output += $"\nThe child exceeded its {timeout.TotalMinutes:0.#} minute deadline and was stopped.";
        return new DevProcessResult(exit, Tail(output), timedOut);
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
        }
        catch (System.ComponentModel.Win32Exception)
        {
        }
    }

    private static string Tail(string value) =>
        value.Length <= OutputLimit ? value : value[^OutputLimit..];
}

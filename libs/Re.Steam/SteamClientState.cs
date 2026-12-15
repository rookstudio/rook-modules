using System.Diagnostics;
using Re.GameKit;

namespace Re.Steam;

/// <summary>What the local Steam client is doing, read only from its pid file and process table.
/// Ownership and login state are not exposed by these local files; they stay unknown.</summary>
public sealed record SteamClientState(bool Running, int? Pid, string Detail)
{
    /// <summary>A client that is not running, with a reason safe to show.</summary>
    public static SteamClientState NotRunning(string detail, int? pid = null) =>
        new(false, pid, detail);
}

/// <summary>Reads Steam's pid file without starting or controlling the client.</summary>
public static class SteamClientProbe
{
    /// <summary>Inspects <paramref name="root"/>. <paramref name="processName"/> is a test seam;
    /// production resolves the process by id and checks that it is a Steam process.</summary>
    public static SteamClientState Inspect(
        string root,
        Func<int, string?>? processName = null,
        string? home = null)
    {
        if (string.IsNullOrWhiteSpace(root))
            return SteamClientState.NotRunning("Steam root is unknown.");

        foreach (var pidFile in PidFiles(root, home))
        {
            if (!File.Exists(pidFile))
                continue;
            string text;
            try
            {
                text = RegularFile.ReadAllText(pidFile).Trim();
            }
            catch (Exception exception) when (exception is
                IOException or UnauthorizedAccessException)
            {
                return SteamClientState.NotRunning(
                    $"Steam pid file '{pidFile}' is unreadable.");
            }
            if (!int.TryParse(text, out var pid) || pid <= 0)
                return SteamClientState.NotRunning($"Steam pid file '{pidFile}' is malformed.");

            var name = processName?.Invoke(pid) ?? ResolveProcessName(pid);
            if (name is not null
                && name.Contains("steam", StringComparison.OrdinalIgnoreCase))
            {
                return new SteamClientState(true, pid, $"Running (pid {pid}).");
            }
            return SteamClientState.NotRunning(
                $"Steam pid {pid} is stale or belongs to '{name ?? "no process"}'.", pid);
        }

        return SteamClientState.NotRunning("Steam is not running (no pid file).");
    }

    private static IEnumerable<string> PidFiles(string root, string? home)
    {
        string full;
        try
        {
            full = Path.GetFullPath(root);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
        {
            yield break;
        }
        yield return Path.Combine(full, "steam.pid");
        var parent = Directory.GetParent(full);
        if (parent is not null)
            yield return Path.Combine(parent.FullName, "steam.pid");

        home ??= Environment.GetEnvironmentVariable("HOME");
        if (string.IsNullOrWhiteSpace(home))
            home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home))
            yield return Path.Combine(home, ".steam", "steam.pid");
    }

    private static string? ResolveProcessName(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.HasExited ? null : process.ProcessName;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }
}

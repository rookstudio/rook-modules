using Re.Module.Sdk;
using Re.Platform;

namespace Re.Module.Discord;

/// <summary>Discovers Discord's local IPC endpoints. Discord desktop creates one Unix socket (or
/// Windows named pipe) per running client; the first connectable one wins.</summary>
internal static class DiscordPipeDiscovery
{
    private const int MaximumSlot = 9;

    internal static IReadOnlyList<string> Candidates(IPlatformEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        if (environment.IsWindows)
        {
            return Enumerable.Range(0, MaximumSlot + 1)
                .Select(slot => $@"\\?\pipe\discord-ipc-{slot}")
                .ToArray();
        }

        var roots = new List<string>();
        AddRoot(roots, environment.GetEnvironmentVariable("XDG_RUNTIME_DIR"));
        AddRoot(roots, Combine(
            environment.GetEnvironmentVariable("XDG_RUNTIME_DIR"), "app", "com.discordapp.Discord"));
        AddRoot(roots, Combine(
            environment.GetEnvironmentVariable("XDG_RUNTIME_DIR"), "app", "com.discordapp.DiscordCanary"));
        AddRoot(roots, environment.GetEnvironmentVariable("TMPDIR"));
        AddRoot(roots, environment.GetEnvironmentVariable("TMP"));
        AddRoot(roots, environment.GetEnvironmentVariable("TEMP"));
        AddRoot(roots, "/tmp");

        var paths = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var root in roots)
        {
            for (var slot = 0; slot <= MaximumSlot; slot++)
            {
                var path = Path.Combine(root, $"discord-ipc-{slot}");
                if (seen.Add(path))
                    paths.Add(path);
            }
        }

        return paths;
    }

    private static void AddRoot(List<string> roots, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return;
        var normalized = value.Trim();
        if (Path.IsPathRooted(normalized))
            roots.Add(normalized);
    }

    private static string? Combine(string? root, params string[] parts)
    {
        if (string.IsNullOrWhiteSpace(root))
            return null;
        var values = new string[parts.Length + 1];
        values[0] = root;
        parts.CopyTo(values, 1);
        return Path.Combine(values);
    }
}

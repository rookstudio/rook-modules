using System.Globalization;
using System.Text;
using Re.Vocab.Core;

namespace Re.Module.Dev;

internal sealed partial class DevOperations
{
    private const int DefaultLogTail = 100;
    private const int MaximumLogTail = 2000;
    private const long MaximumTailWindow = 16L * 1024 * 1024;

    private ProductCommandResult Logs(DevLogsInput input)
    {
        var tail = DefaultLogTail;
        if (!string.IsNullOrWhiteSpace(input.Tail))
        {
            if (!int.TryParse(input.Tail, NumberStyles.None, CultureInfo.InvariantCulture, out tail)
                || tail is < 1 or > MaximumLogTail)
            {
                return ProductCommandResult.Failure(
                    $"'{input.Tail}' is not a line count between 1 and {MaximumLogTail}.");
            }
        }

        var runtimeRoot = Path.GetDirectoryName(info.DaemonSocket);
        if (string.IsNullOrWhiteSpace(runtimeRoot))
            return ProductCommandResult.Failure("The active profile has no daemon runtime directory.");
        runtimeRoot = Path.GetFullPath(runtimeRoot);

        var includeDaemon = input.Daemon || !input.Sessions;
        var daemonPath = Path.Combine(runtimeRoot, "daemon.log");
        var daemonFile = ConfinedFile(runtimeRoot, daemonPath);
        IReadOnlyList<string> lines = includeDaemon && daemonFile is not null
            ? ReadTail(daemonFile, tail)
            : [];

        var processesPath = Path.Combine(runtimeRoot, "processes");
        var sessions = input.Sessions ? ReadSessions(runtimeRoot, processesPath) : [];

        var fields = new List<ResultField> { new("Runtime", runtimeRoot) };
        if (includeDaemon)
        {
            if (daemonFile is null)
            {
                fields.Add(new ResultField("Daemon log", $"no log at {daemonPath}"));
            }
            else
            {
                fields.Add(new ResultField("Daemon log", daemonFile));
                fields.Add(new ResultField(
                    "Lines", lines.Count.ToString(CultureInfo.InvariantCulture)));
                foreach (var line in lines)
                    fields.Add(new ResultField("Line", line));
            }
        }
        if (input.Sessions)
        {
            if (!Directory.Exists(processesPath))
            {
                fields.Add(new ResultField("Sessions", $"no sessions at {processesPath}"));
            }
            else
            {
                fields.Add(new ResultField(
                    "Sessions", sessions.Count.ToString(CultureInfo.InvariantCulture)));
                foreach (var session in sessions)
                {
                    fields.Add(new ResultField(
                        "Session",
                        $"{session.Id} {session.Bytes.ToString(CultureInfo.InvariantCulture)} bytes "
                        + session.LastWrite.ToString("O", CultureInfo.InvariantCulture)));
                }
            }
        }

        return new ProductCommandResult(
            true,
            fields,
            new DevLogsView(
                runtimeRoot,
                daemonPath,
                daemonFile is not null,
                lines,
                processesPath,
                sessions,
                tail));
    }

    /// <summary>Enumerates one <c>&lt;id&gt;.log</c> per process session inside the runtime root.
    /// A log that resolves outside the root is ignored, never read.</summary>
    private static IReadOnlyList<DevLogSession> ReadSessions(string runtimeRoot, string directory)
    {
        var sessions = new List<DevLogSession>();
        if (!Directory.Exists(directory))
            return sessions;
        try
        {
            var target = Directory.ResolveLinkTarget(directory, returnFinalTarget: true);
            if (target is not null
                && !IsInside(runtimeRoot, Path.GetFullPath(target.FullName)))
            {
                return sessions;
            }
        }
        catch (IOException)
        {
            return sessions;
        }
        catch (UnauthorizedAccessException)
        {
            return sessions;
        }

        foreach (var file in Directory.EnumerateFiles(directory, "*.log", SearchOption.TopDirectoryOnly))
        {
            var confined = ConfinedFile(runtimeRoot, file);
            if (confined is null)
                continue;
            try
            {
                var metadata = new FileInfo(confined);
                sessions.Add(new DevLogSession(
                    Path.GetFileNameWithoutExtension(confined),
                    confined,
                    metadata.Length,
                    metadata.LastWriteTimeUtc));
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
        return sessions
            .OrderByDescending(session => session.LastWrite)
            .ThenBy(session => session.Id, StringComparer.Ordinal)
            .ToArray();
    }

    /// <summary>Returns a file only when its full path and final link target stay inside
    /// <paramref name="root"/>.</summary>
    private static string? ConfinedFile(string root, string path)
    {
        var full = Path.GetFullPath(path);
        if (!IsInside(root, full) || !File.Exists(full))
            return null;
        try
        {
            var target = File.ResolveLinkTarget(full, returnFinalTarget: true);
            if (target is not null && !IsInside(root, Path.GetFullPath(target.FullName)))
                return null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
        return full;
    }

    private static bool IsInside(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        return relative != ".."
            && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            && !Path.IsPathRooted(relative);
    }

    /// <summary>Reads at most <paramref name="count"/> trailing lines. The file is read from the end
    /// in growing blocks so a large daemon log is not decoded in full to show its last lines.</summary>
    private static IReadOnlyList<string> ReadTail(string path, int count)
    {
        using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        var length = stream.Length;
        if (length == 0)
            return [];
        var block = Math.Min(length, 64L * 1024);
        while (true)
        {
            var start = length - block;
            var buffer = new byte[block];
            stream.Seek(start, SeekOrigin.Begin);
            stream.ReadExactly(buffer, 0, buffer.Length);
            var lines = SplitTail(Encoding.UTF8.GetString(buffer), start > 0);
            if (lines.Count >= count || start == 0 || block >= MaximumTailWindow)
            {
                return lines.Count <= count
                    ? lines
                    : lines.Skip(lines.Count - count).ToArray();
            }
            block = Math.Min(Math.Min(length, block * 2), MaximumTailWindow);
        }
    }

    private static List<string> SplitTail(string text, bool dropFirstPartial)
    {
        var parts = text.Split('\n');
        var lines = new List<string>(parts.Length);
        for (var index = 0; index < parts.Length; index++)
        {
            if (dropFirstPartial && index == 0)
                continue;
            var line = parts[index];
            if (line.Length > 0 && line[^1] == '\r')
                line = line[..^1];
            lines.Add(line);
        }
        if (lines.Count > 0 && lines[^1].Length == 0 && text.EndsWith('\n'))
            lines.RemoveAt(lines.Count - 1);
        if (!dropFirstPartial && lines.Count > 0)
            lines[0] = lines[0].TrimStart('\uFEFF');
        return lines;
    }
}

/// <summary>One process session log inside the profile runtime root.</summary>
internal sealed record DevLogSession(
    string Id,
    string Path,
    long Bytes,
    DateTime LastWrite);

/// <summary>The typed result of the read-only profile log view.</summary>
internal sealed record DevLogsView(
    string RuntimeRoot,
    string DaemonLogPath,
    bool DaemonLogExists,
    IReadOnlyList<string> DaemonLines,
    string ProcessesPath,
    IReadOnlyList<DevLogSession> Sessions,
    int Tail)
{
    public int PayloadSchemaVersion { get; init; } = DevPayload.SchemaVersion;
}

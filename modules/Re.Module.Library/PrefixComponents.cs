using System.Text.Json;

namespace Re.Module.Library;

/// <summary>The directory layout of an initialized Wine/Proton prefix.</summary>
internal sealed record PrefixLayout(
    string Prefix,
    bool Win64,
    string System32,
    string? SysWow64)
{
    internal string Arch => Win64 ? "win64" : "win32";

    internal string? Destination(string arch) =>
        arch == "x64"
            ? Win64 ? System32 : null
            : arch == "x86"
                ? Win64 ? SysWow64 : System32
                : null;
}

/// <summary>One installed component in a prefix. Backups make a revert independent of the
/// component store, and the override map records both what Rook set and what was there before.</summary>
internal sealed record PrefixComponentRecord(
    string Kind,
    string ComponentId,
    string Version,
    IReadOnlyList<PrefixComponentFile> Files,
    IReadOnlyDictionary<string, string?> PreviousOverrides,
    IReadOnlyDictionary<string, string> AppliedOverrides,
    DateTimeOffset AppliedAt);

internal sealed record PrefixComponentFile(
    string Arch,
    string Name,
    string Destination,
    string Backup,
    bool Existed,
    string Sha256);

internal sealed record PrefixComponentManifest(
    int SchemaVersion,
    List<PrefixComponentRecord> Components);

/// <summary>Installs verified DLL sets into a prefix with backups and a manifest, and restores
/// them on revert. Profile overrides are applied by the operation layer, not here.</summary>
internal static class PrefixComponents
{
    internal const string OverrideValue = "n,b";
    private const int ManifestSchemaVersion = 1;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    internal static PrefixLayout ReadLayout(string prefix)
    {
        var full = Path.GetFullPath(prefix);
        if (!Directory.Exists(full))
        {
            throw new ComponentException(
                ComponentErrors.PrefixMissing,
                $"The prefix directory does not exist: {full}. Initialize it first.");
        }

        var registry = Path.Combine(full, "system.reg");
        if (!File.Exists(registry))
        {
            throw new ComponentException(
                ComponentErrors.PrefixMissing,
                $"The prefix is not initialized: {full}. Run 'rl library prefix init' first.");
        }

        var system32 = Path.Combine(full, "drive_c", "windows", "system32");
        if (!Directory.Exists(system32))
        {
            throw new ComponentException(
                ComponentErrors.PrefixMissing,
                $"The prefix has no drive_c/windows/system32: {full}.");
        }

        bool win32;
        try
        {
            win32 = File.ReadAllText(registry)
                .Contains("#arch=win32", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is
            IOException or UnauthorizedAccessException)
        {
            throw new ComponentException(
                ComponentErrors.PrefixMissing,
                $"Could not read the prefix registry: {exception.Message}");
        }

        var syswow64 = Path.Combine(full, "drive_c", "windows", "syswow64");
        return new PrefixLayout(
            full,
            !win32,
            system32,
            Directory.Exists(syswow64) ? syswow64 : null);
    }

    internal static PrefixComponentRecord? Find(string prefix, string kind)
    {
        var manifest = ReadManifest(prefix);
        return manifest.Components.FirstOrDefault(component =>
            component.Kind.Equals(kind, StringComparison.Ordinal));
    }

    internal static IReadOnlyList<PrefixComponentRecord> Records(string prefix) =>
        ReadManifest(prefix).Components;

    internal static IReadOnlyList<string> MissingFiles(string prefix)
    {
        var missing = new List<string>();
        foreach (var file in ReadManifest(prefix).Components.SelectMany(item => item.Files))
        {
            if (!File.Exists(SafePath(prefix, file.Destination)))
                missing.Add(file.Destination);
        }

        return missing;
    }

    internal static IReadOnlyList<PrefixComponentView> Status(string prefix)
    {
        var manifest = ReadManifest(prefix);
        return manifest.Components.Select(component => new PrefixComponentView(
            component.Kind,
            component.ComponentId,
            component.Version,
            component.Files.Count,
            component.AppliedAt)).ToArray();
    }

    internal static PrefixComponentRecord Apply(
        PrefixLayout layout,
        ManagedComponent component,
        IReadOnlyDictionary<string, string?> previousOverrides,
        IReadOnlyDictionary<string, string> appliedOverrides)
    {
        var manifest = ReadManifest(layout.Prefix);
        if (manifest.Components.Any(item =>
            item.Kind.Equals(component.Kind, StringComparison.Ordinal)))
        {
            throw new ComponentException(
                ComponentErrors.AlreadyApplied,
                $"{component.Kind} is already installed in {layout.Prefix}. Revert it first.");
        }

        var selected = component.Files
            .Where(file => layout.Destination(file.Arch) is not null)
            .ToArray();
        if (selected.Length == 0)
        {
            throw new ComponentException(
                ComponentErrors.PrefixUnsupported,
                $"No {component.Kind} files match the {(layout.Win64 ? "win64" : "win32")} prefix.");
        }

        var occupied = manifest.Components
            .SelectMany(item => item.Files)
            .Select(file => file.Destination)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var file in selected)
        {
            var destination = Path.Combine(layout.Destination(file.Arch)!, file.Name);
            var relative = Relative(layout.Prefix, destination);
            if (occupied.Contains(relative))
            {
                throw new ComponentException(
                    ComponentErrors.FileConflict,
                    $"Another component already owns {relative}.");
            }
        }

        var changes = new List<ApplyChange>();
        try
        {
            foreach (var file in selected)
            {
                var source = SafePath(component.Root, file.RelativePath);
                if (!File.Exists(source))
                {
                    throw new ComponentException(
                        ComponentErrors.FilesMissing,
                        $"The verified component file is missing: {source}.");
                }

                var actual = VerifiedArchive.HashAsync(source, "sha256", CancellationToken.None)
                    .GetAwaiter().GetResult();
                if (!actual.Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new ComponentException(
                        ComponentErrors.ChecksumMismatch,
                        $"Component file changed after install: {file.RelativePath}.");
                }

                var destination = Path.Combine(layout.Destination(file.Arch)!, file.Name);
                var backup = SafePath(
                    layout.Prefix,
                    Path.Combine(".rook", "backups", component.Kind, file.Arch + "-" + file.Name));
                var existed = File.Exists(destination);
                changes.Add(new ApplyChange(file, destination, backup, existed));
            }

            Directory.CreateDirectory(SafePath(layout.Prefix, Path.Combine(".rook", "backups", component.Kind)));
            foreach (var change in changes)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(change.Destination)!);
                if (change.Existed)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(change.Backup)!);
                    File.Copy(change.Destination, change.Backup, overwrite: true);
                }

                File.Copy(
                    SafePath(component.Root, change.File.RelativePath),
                    change.Destination,
                    overwrite: true);
            }

            var files = changes.Select(change => new PrefixComponentFile(
                change.File.Arch,
                change.File.Name,
                Relative(layout.Prefix, change.Destination),
                Relative(layout.Prefix, change.Backup),
                change.Existed,
                change.File.Sha256)).ToArray();
            var record = new PrefixComponentRecord(
                component.Kind,
                component.Id,
                component.Version,
                files,
                previousOverrides,
                appliedOverrides,
                DateTimeOffset.UtcNow);
            manifest.Components.Add(record);
            try
            {
                WriteManifest(layout.Prefix, manifest);
            }
            catch
            {
                manifest.Components.Remove(record);
                Rollback(layout.Prefix, changes);
                throw;
            }

            return record;
        }
        catch (ComponentException)
        {
            Rollback(layout.Prefix, changes);
            throw;
        }
        catch (Exception exception) when (exception is
            IOException or UnauthorizedAccessException)
        {
            Rollback(layout.Prefix, changes);
            throw new ComponentException(
                ComponentErrors.ApplyFailed,
                $"Could not write the component into the prefix: {exception.Message}");
        }
    }

    internal static PrefixComponentRecord Revert(string prefix, string kind)
    {
        var manifest = ReadManifest(prefix);
        var record = manifest.Components.FirstOrDefault(component =>
            component.Kind.Equals(kind, StringComparison.Ordinal))
            ?? throw new ComponentException(
                ComponentErrors.NotApplied,
                $"{kind} is not installed in {prefix}.");

        foreach (var file in record.Files)
        {
            var destination = SafePath(prefix, file.Destination);
            var backup = SafePath(prefix, file.Backup);
            if (file.Existed && !File.Exists(backup))
            {
                throw new ComponentException(
                    ComponentErrors.RevertFailed,
                    $"The backup for {file.Destination} is missing; the prefix was not changed.");
            }
        }

        try
        {
            foreach (var file in record.Files)
            {
                var destination = SafePath(prefix, file.Destination);
                var backup = SafePath(prefix, file.Backup);
                if (file.Existed)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    File.Copy(backup, destination, overwrite: true);
                }
                else if (File.Exists(destination))
                {
                    File.Delete(destination);
                }
            }

            manifest.Components.Remove(record);
            WriteManifest(prefix, manifest);
            foreach (var file in record.Files)
            {
                var backup = SafePath(prefix, file.Backup);
                if (File.Exists(backup))
                    File.Delete(backup);
            }
        }
        catch (ComponentException)
        {
            throw;
        }
        catch (Exception exception) when (exception is
            IOException or UnauthorizedAccessException)
        {
            throw new ComponentException(
                ComponentErrors.RevertFailed,
                $"Could not restore the prefix: {exception.Message}");
        }

        return record;
    }

    private static PrefixComponentManifest ReadManifest(string prefix)
    {
        var path = ManifestPath(prefix);
        if (!File.Exists(path))
            return new PrefixComponentManifest(ManifestSchemaVersion, []);

        try
        {
            var manifest = JsonSerializer.Deserialize<PrefixComponentManifest>(
                File.ReadAllText(path), Json);
            if (manifest is null || manifest.SchemaVersion != ManifestSchemaVersion
                || manifest.Components is null)
            {
                throw new ComponentException(
                    ComponentErrors.ManifestInvalid,
                    $"The prefix component manifest has an unsupported schema: {path}.");
            }

            foreach (var component in manifest.Components)
            {
                foreach (var file in component.Files)
                {
                    _ = SafePath(prefix, file.Destination);
                    _ = SafePath(prefix, file.Backup);
                }
            }

            return manifest;
        }
        catch (ComponentException)
        {
            throw;
        }
        catch (Exception exception) when (exception is
            IOException or UnauthorizedAccessException or JsonException)
        {
            throw new ComponentException(
                ComponentErrors.ManifestInvalid,
                $"Could not read the prefix component manifest: {exception.Message}");
        }
    }

    private static void WriteManifest(string prefix, PrefixComponentManifest manifest)
    {
        var path = ManifestPath(prefix);
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        var temporary = path + ".tmp-" + Guid.NewGuid().ToString("n");
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(manifest, Json));
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception exception) when (exception is
            IOException or UnauthorizedAccessException)
        {
            TryDelete(temporary);
            throw new ComponentException(
                ComponentErrors.ManifestInvalid,
                $"Could not write the prefix component manifest: {exception.Message}");
        }
    }

    private static void Rollback(string prefix, IReadOnlyList<ApplyChange> changes)
    {
        foreach (var change in changes.Reverse())
        {
            try
            {
                if (change.Existed && File.Exists(change.Backup))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(change.Destination)!);
                    File.Copy(change.Backup, change.Destination, overwrite: true);
                    File.Delete(change.Backup);
                }
                else if (!change.Existed && File.Exists(change.Destination))
                {
                    File.Delete(change.Destination);
                }
            }
            catch (Exception exception) when (exception is
                IOException or UnauthorizedAccessException)
            {
                // Keep the original failure; the manifest was not committed.
            }
        }
    }

    private static string ManifestPath(string prefix) =>
        SafePath(prefix, Path.Combine(".rook", "components.json"));

    private static string Relative(string root, string path) =>
        Path.GetRelativePath(root, path).Replace('\\', '/');

    private static string SafePath(string root, string relative)
    {
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root))
            + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(root, relative));
        if (!full.StartsWith(fullRoot, StringComparison.Ordinal))
        {
            throw new ComponentException(
                ComponentErrors.ManifestInvalid,
                $"The component manifest path escapes the prefix: {relative}");
        }

        return full;
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception exception) when (exception is
            IOException or UnauthorizedAccessException)
        {
            // Best effort; the original failure is the useful diagnostic.
        }
    }

    private sealed record ApplyChange(
        ManagedComponentFile File,
        string Destination,
        string Backup,
        bool Existed);
}

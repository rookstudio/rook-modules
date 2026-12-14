using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Re.GameFamilies.Content;
using Re.GameFamilies.Loaders;
using Re.GameKit;
using Re.Product;
using Re.Vocab.Core;

namespace Re.Module.Recipes;

/// <summary>A portable profile archive: package identities plus the exact owned bytes. Export reads
/// only files the profile document already owns; import validates every path, digest and package
/// reference before it writes anything, so an archive can never introduce an unowned path, a
/// traversing name or a file whose bytes do not match its record.</summary>
internal sealed record RecipeProfileArchive
{
    public const int SupportedSchema = 1;
    public const int MaximumFiles = 10_000;
    public const long MaximumFileBytes = 64L * 1024 * 1024;
    public const long MaximumTotalBytes = 256L * 1024 * 1024;

    public int Schema { get; init; }
    public string PackId { get; init; } = string.Empty;
    public string Family { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public IReadOnlyList<RecipeProfileArchiveFile>? Files { get; init; }
    public IReadOnlyList<InstalledPackage>? Packages { get; init; }
    public IReadOnlyList<string>? LoadOrder { get; init; }

    /// <summary>Builds the archive from one profile on disk. A missing or changed owned file
    /// refuses the export rather than producing an archive that lies about its contents.</summary>
    public static RecipeProfileArchive Capture(
        GamePack pack,
        string profileName,
        ProfileDocument document,
        LoaderLayout layout)
    {
        ArgumentNullException.ThrowIfNull(pack);
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(layout);
        var files = new List<RecipeProfileArchiveFile>();
        long total = 0;
        foreach (var package in document.Packages)
        {
            foreach (var file in package.Files)
            {
                if (!PathSafety.TryRelative(file.Path, out var relative)
                    || !string.Equals(relative, file.Path, StringComparison.Ordinal))
                {
                    throw new InvalidDataException(
                        $"Package '{package.Key}' owns an unsafe path '{file.Path}'.");
                }
                var path = PathSafety.CombineWithin(layout.ProfileRoot(profileName), relative);
                if (!File.Exists(path))
                {
                    throw new InvalidDataException(
                        $"Package '{package.Key}' owns '{file.Path}', which is missing from the "
                        + "profile. Repair the profile before exporting it.");
                }
                var bytes = File.ReadAllBytes(path);
                var digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
                if (!string.Equals(digest, file.Sha256, StringComparison.Ordinal))
                {
                    throw new InvalidDataException(
                        $"Package '{package.Key}' owns '{file.Path}', which changed after it was "
                        + "installed. Remove or reinstall that package before exporting.");
                }
                total = checked(total + bytes.LongLength);
                if (files.Count >= MaximumFiles || total > MaximumTotalBytes
                    || bytes.LongLength > MaximumFileBytes)
                {
                    throw new InvalidDataException(
                        "The profile is larger than the portable archive limits (10000 files, "
                        + "64 MiB per file, 256 MiB total).");
                }
                files.Add(new RecipeProfileArchiveFile(
                    relative,
                    digest,
                    Convert.ToBase64String(bytes)));
            }
        }

        return new RecipeProfileArchive
        {
            Schema = SupportedSchema,
            PackId = pack.Id,
            Family = pack.Family,
            Name = profileName,
            Files = files.OrderBy(file => file.Path, StringComparer.Ordinal).ToArray(),
            Packages = document.Packages.OrderBy(package => package.Key, StringComparer.Ordinal).ToArray(),
            LoadOrder = ProfileOrder.Reconcile(document, document.LoadOrder),
        };
    }

    /// <summary>The decoded files, keyed by their validated relative path. A caller uses this only
    /// after <see cref="Validate"/> returned no errors.</summary>
    public IReadOnlyDictionary<string, byte[]> DecodeFiles()
    {
        var decoded = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var file in Files ?? [])
            decoded[file.Path] = Convert.FromBase64String(file.Data);
        return decoded;
    }

    /// <summary>Validates the archive against the pack it is imported into and an explicit profile
    /// name. Nothing here touches the filesystem.</summary>
    public IReadOnlyList<string> Validate(string packId, string family, string profileName)
    {
        var errors = new List<string>();
        if (Schema != SupportedSchema)
            errors.Add($"archive schema {Schema} is not {SupportedSchema}");
        if (!string.Equals(PackId, packId, StringComparison.Ordinal))
            errors.Add($"archive pack '{PackId}' is not '{packId}'");
        if (!string.Equals(Family, family, StringComparison.Ordinal))
            errors.Add($"archive family '{Family}' is not '{family}'");
        if (!PathSafety.TryFileStem(Name, 64, out _))
            errors.Add($"archive profile '{Name}' is not a safe directory name");
        if (!PathSafety.TryFileStem(profileName, 64, out _))
            errors.Add($"profile name '{profileName}' is not a safe directory name");
        if (Files is null || Packages is null)
        {
            errors.Add("archive files or packages are missing");
            return errors;
        }
        if (Files.Count > MaximumFiles)
            errors.Add($"archive carries more than {MaximumFiles} files");

        var byPath = new Dictionary<string, RecipeProfileArchiveFile>(StringComparer.Ordinal);
        long total = 0;
        foreach (var file in Files)
        {
            if (file is null || string.IsNullOrEmpty(file.Path))
            {
                errors.Add("archive contains an empty file entry");
                continue;
            }
            if (!PathSafety.TryRelative(file.Path, out var relative)
                || !string.Equals(relative, file.Path, StringComparison.Ordinal)
                || file.Path.Contains('\\', StringComparison.Ordinal))
            {
                errors.Add($"archive path '{file.Path}' is not a normalized relative path");
                continue;
            }
            if (!byPath.TryAdd(relative, file))
            {
                errors.Add($"archive path '{relative}' appears twice");
                continue;
            }
            if (string.IsNullOrEmpty(file.Data))
            {
                errors.Add($"archive file '{relative}' has no bytes");
                continue;
            }
            if (!IsSha256(file.Sha256))
            {
                errors.Add($"archive file '{relative}' has no lowercase SHA-256");
                continue;
            }
            byte[] bytes;
            try
            {
                bytes = Convert.FromBase64String(file.Data);
            }
            catch (FormatException)
            {
                errors.Add($"archive file '{relative}' is not valid base64");
                continue;
            }
            if (bytes.LongLength > MaximumFileBytes)
            {
                errors.Add($"archive file '{relative}' is larger than {MaximumFileBytes} bytes");
                continue;
            }
            total = checked(total + bytes.LongLength);
            if (total > MaximumTotalBytes)
            {
                errors.Add($"archive is larger than {MaximumTotalBytes} bytes");
                break;
            }
            var digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
            if (!string.Equals(digest, file.Sha256, StringComparison.Ordinal))
                errors.Add($"archive file '{relative}' does not match its SHA-256");
        }

        var packageKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var owned = new HashSet<string>(StringComparer.Ordinal);
        foreach (var package in Packages)
        {
            if (package is null)
            {
                errors.Add("archive contains an empty package entry");
                continue;
            }
            if (!packageKeys.Add(package.Key))
            {
                errors.Add($"archive package '{package.Key}' appears twice");
                continue;
            }
            if (!PackageSpec.TryParse(
                    $"{package.Namespace}/{package.Name}@{package.Version}",
                    out _))
            {
                errors.Add($"archive package '{package.Key}' has an invalid identity");
            }
            foreach (var file in package.Files ?? [])
            {
                if (file is null || !byPath.TryGetValue(file.Path, out var archived))
                {
                    errors.Add(
                        $"package '{package.Key}' owns '{file?.Path}', which the archive does not "
                        + "carry");
                    continue;
                }
                if (!owned.Add(file.Path))
                {
                    errors.Add($"file '{file.Path}' is owned by more than one package");
                    continue;
                }
                if (!string.Equals(archived.Sha256, file.Sha256, StringComparison.Ordinal))
                {
                    errors.Add(
                        $"package '{package.Key}' records a different digest for '{file.Path}'");
                }
            }
        }

        foreach (var path in byPath.Keys.Where(path => !owned.Contains(path)))
            errors.Add($"archive file '{path}' is not owned by any package");
        if (LoadOrder is { } loadOrder)
        {
            var seenOrder = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var key in loadOrder)
            {
                if (!packageKeys.Contains(key) || !seenOrder.Add(key))
                {
                    errors.Add(
                        $"archive load order names an unknown or duplicate package '{key}'");
                }
            }
        }
        return errors;
    }

    private static bool IsSha256(string? value) =>
        value is { Length: 64 }
        && value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');
}

/// <summary>One owned file inside a portable profile archive.</summary>
internal sealed record RecipeProfileArchiveFile(string Path, string Sha256, string Data);

internal static class RecipeProfileArchiveJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        ReadCommentHandling = JsonCommentHandling.Disallow,
        AllowTrailingCommas = false,
    };
}

/// <summary>What an export or import did, rendered like every other recipe action.</summary>
internal sealed record RecipeProfileArchiveView(
    bool Succeeded,
    string Action,
    string Profile,
    int Packages,
    int Files,
    string? Path) : ICommandOutcome, IPresentableResult
{
    public IReadOnlyList<ResultField> Describe() =>
    [
        new("Action", Action),
        new("Profile", Profile),
        new("Packages", Packages.ToString(System.Globalization.CultureInfo.InvariantCulture)),
        new("Files", Files.ToString(System.Globalization.CultureInfo.InvariantCulture)),
        new("Path", Path),
    ];
}

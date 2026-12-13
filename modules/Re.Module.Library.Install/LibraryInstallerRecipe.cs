using System.Security.Cryptography;
using System.Text.Json;

namespace Re.Module.Library.Install;

/// <summary>A validated recipe and the exact bytes its hash covers.</summary>
internal sealed record LoadedInstallRecipe(
    InstallRecipe Recipe,
    string Path,
    string Hash,
    string Text);

/// <summary>Loads JSON or the supported YAML subset and validates every step before planning.</summary>
internal static class LibraryInstallerRecipe
{
    private static readonly HashSet<string> StepTypes = new(StringComparer.Ordinal)
    {
        "download", "extract", "copy", "move", "chmodx", "execute", "write_file", "write_json",
        "wine",
    };

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static LoadedInstallRecipe Load(string path)
    {
        var full = System.IO.Path.GetFullPath(LibraryText.ExpandPath(path));
        if (!File.Exists(full))
        {
            throw new InstallerException(
                InstallerErrors.RecipeMissing, $"Installer recipe not found: {full}");
        }

        string text;
        try
        {
            text = File.ReadAllText(full);
        }
        catch (Exception exception) when (exception is
            IOException or UnauthorizedAccessException)
        {
            throw new InstallerException(
                InstallerErrors.RecipeMissing,
                $"Could not read installer recipe: {exception.Message}");
        }

        InstallRecipe? recipe;
        try
        {
            recipe = Path.GetExtension(full).ToLowerInvariant() switch
            {
                ".yaml" or ".yml" => FromYaml(text),
                _ => JsonSerializer.Deserialize<InstallRecipe>(text, Json),
            };
        }
        catch (InstallerException)
        {
            throw;
        }
        catch (Exception exception) when (exception is JsonException or FormatException
            or ArgumentException)
        {
            throw new InstallerException(
                InstallerErrors.RecipeInvalid,
                $"Could not parse installer recipe: {exception.Message}");
        }

        if (recipe is null)
        {
            throw new InstallerException(
                InstallerErrors.RecipeInvalid, "The installer recipe is empty.");
        }

        Validate(recipe);
        return new LoadedInstallRecipe(
            recipe,
            full,
            Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text))),
            text);
    }

    private static InstallRecipe? FromYaml(string text)
    {
        var value = YamlSubset.Parse(text);
        var json = JsonSerializer.Serialize(value, Json);
        return JsonSerializer.Deserialize<InstallRecipe>(json, Json);
    }

    private static void Validate(InstallRecipe recipe)
    {
        if (recipe.SchemaVersion != 1)
        {
            throw Invalid("schemaVersion must be 1.");
        }

        if (!IsValidId(recipe.Id))
            throw Invalid("id must be 1-64 characters: letters, digits, '.', '_' or '-'.");
        if (string.IsNullOrWhiteSpace(recipe.Name))
            throw Invalid("name is required.");
        if (recipe.Stages is not { Count: > 0 })
            throw Invalid("at least one stage is required.");

        if (recipe.Game is { } game)
        {
            if (game.Id is not null && !IsValidId(game.Id))
                throw Invalid($"game.id '{game.Id}' is invalid.");
            if (game.Executable is not null)
                ValidateRelative(game.Executable, "game.executable");
            if (game.Prefix is not null)
                ValidateRelative(game.Prefix, "game.prefix");
            if (game.RunnerKind is not null
                && !LibraryRunnerKinds.IsKnown(game.RunnerKind))
            {
                throw Invalid($"game.runnerKind '{game.RunnerKind}' is unknown.");
            }

            if (game.WineArch is not null && game.WineArch is not ("win32" or "win64"))
                throw Invalid("game.wineArch must be win32 or win64.");

            var kind = game.RunnerKind is { Length: > 0 } requestedKind
                ? LibraryRunnerKinds.Normalize(requestedKind)
                : !string.IsNullOrWhiteSpace(game.Prefix)
                    ? LibraryRunnerKinds.Wine
                    : LibraryRunnerKinds.Infer(game.Runner, null);
            if (!LibraryRunnerKinds.IsSupportedOnCurrentHost(kind))
            {
                throw Invalid(LibraryRunnerKinds.UnsupportedMessage(kind));
            }

            if (game.WineArch is not null && kind != LibraryRunnerKinds.Wine)
            {
                throw Invalid("game.wineArch only applies to a wine runner.");
            }

            if (game.Environment is { Count: > 0 } environment
                && environment.Any(pair =>
                    string.IsNullOrWhiteSpace(pair.Key)
                    || pair.Key.Contains('=', StringComparison.Ordinal)
                    || pair.Key.Contains('\0', StringComparison.Ordinal)
                    || pair.Value.Contains('\0', StringComparison.Ordinal)))
            {
                throw Invalid(
                    "game.environment keys must be non-empty and contain no '=' or NUL; "
                    + "values cannot contain NUL.");
            }
        }

        foreach (var stage in recipe.Stages)
        {
            if (string.IsNullOrWhiteSpace(stage.Name))
                throw Invalid("every stage needs a name.");
            if (stage.Steps is not { Count: > 0 })
                throw Invalid($"stage '{stage.Name}' has no steps.");
            foreach (var step in stage.Steps)
                ValidateStep(stage, step);
        }
    }

    private static void ValidateStep(InstallStage stage, InstallStep step)
    {
        var type = step.Type?.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(type) || !StepTypes.Contains(type))
            throw Invalid($"stage '{stage.Name}' uses unknown step type '{step.Type}'.");

        switch (type)
        {
            case "download":
                if (string.IsNullOrWhiteSpace(step.Url)
                    || !Uri.TryCreate(step.Url, UriKind.Absolute, out var uri)
                    || uri.Scheme is not ("https" or "http" or "file"))
                    throw Invalid($"download in '{stage.Name}' needs an http(s) or file URL.");
                if (string.IsNullOrWhiteSpace(step.To))
                    throw Invalid($"download in '{stage.Name}' needs a relative destination.");
                ValidateRelative(step.To, "download.to");
                var algorithm = (step.HashAlgorithm ?? "sha256").Trim().ToLowerInvariant();
                if (algorithm is not ("sha256" or "sha512"))
                    throw Invalid($"download in '{stage.Name}' has an invalid hash algorithm.");
                var expected = algorithm == "sha512" ? 128 : 64;
                if (step.Hash is null
                    || step.Hash.Trim().Length != expected
                    || !step.Hash.Trim().All(char.IsAsciiHexDigit))
                    throw Invalid($"download in '{stage.Name}' needs a {algorithm} checksum.");
                if (step.Bytes is <= 0)
                    throw Invalid($"download in '{stage.Name}' needs a positive byte count.");
                break;
            case "extract":
                if (string.IsNullOrWhiteSpace(step.Archive))
                    throw Invalid($"extract in '{stage.Name}' needs an archive name.");
                if (step.To is not null)
                    ValidateRelative(step.To, "extract.to");
                break;
            case "copy":
            case "move":
                if (string.IsNullOrWhiteSpace(step.From) || string.IsNullOrWhiteSpace(step.To))
                    throw Invalid($"{type} in '{stage.Name}' needs from and to.");
                ValidateRelative(step.From, type + ".from");
                ValidateRelative(step.To, type + ".to");
                break;
            case "chmodx":
                if (string.IsNullOrWhiteSpace(step.Path))
                    throw Invalid($"chmodx in '{stage.Name}' needs a path.");
                ValidateRelative(step.Path, "chmodx.path");
                break;
            case "execute":
                if (string.IsNullOrWhiteSpace(step.Program))
                    throw Invalid($"execute in '{stage.Name}' needs a program.");
                ValidateRelative(step.Program, "execute.program");
                if (step.WorkDir is not null)
                    ValidateRelative(step.WorkDir, "execute.workDir");
                break;
            case "write_file":
            case "write_json":
                if (string.IsNullOrWhiteSpace(step.Path))
                    throw Invalid($"{type} in '{stage.Name}' needs a path.");
                ValidateRelative(step.Path, type + ".path");
                if (step.Content is null)
                    throw Invalid($"{type} in '{stage.Name}' needs content.");
                if (type == "write_json")
                {
                    try
                    {
                        using var _ = JsonDocument.Parse(step.Content);
                    }
                    catch (JsonException exception)
                    {
                        throw Invalid(
                            $"write_json in '{stage.Name}' is not valid JSON: {exception.Message}");
                    }
                }
                break;
            case "wine":
                if (string.IsNullOrWhiteSpace(step.Command))
                    throw Invalid($"wine in '{stage.Name}' needs a command.");
                if (step.Prefix is not null)
                    ValidateRelative(step.Prefix, "wine.prefix");
                break;
        }
    }

    internal static void ValidateRelative(string value, string field)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw Invalid($"{field} must not be blank.");
        if (Path.IsPathRooted(value) || value.Contains('\\'))
            throw Invalid($"{field} must be a relative POSIX path.");
        var normalized = value.Replace('/', Path.DirectorySeparatorChar);
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        var full = Path.GetFullPath(Path.Combine(root, normalized));
        if (!full.Equals(root, StringComparison.Ordinal)
            && !full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new InstallerException(
                InstallerErrors.PathEscape, $"{field} escapes the installation root.");
        }
    }

    private static bool IsValidId(string value)
    {
        if (value.Length is 0 or > 64 || !char.IsAsciiLetterOrDigit(value[0]))
            return false;
        return value.All(character =>
            char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-');
    }

    private static InstallerException Invalid(string message) =>
        new(InstallerErrors.RecipeInvalid, message);
}

using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Re.GameKit;
using Re.Product;

namespace Re.Module.Recipes;

/// <summary>Durable local state for the separately shipped pack feed. The state selects one
/// signed generation; it is not trusted as pack content, because every load verifies the
/// generation's index signature and digests again.</summary>
internal sealed record PackFeedState(
    int Schema = 1,
    string? Active = null,
    string? Previous = null,
    string? UpdatedUtc = null,
    string? Source = null);

internal static class PackFeedJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        WriteIndented = true,
    };
}

/// <summary>Paths and state for feed generations. A legacy flat feed is still accepted; a state
/// file selects a generation only when the target directory contains an index and signature.</summary>
internal static class PackFeedLayout
{
    internal const string RootName = "recipe-packs";
    internal const string StateName = "feed.json";
    internal const string GenerationsName = "generations";

    public static string Root(string dataRoot) =>
        Path.Combine(dataRoot, RootName);

    public static string StatePath(string dataRoot) =>
        Path.Combine(Root(dataRoot), StateName);

    public static string GenerationsRoot(string dataRoot) =>
        Path.Combine(Root(dataRoot), GenerationsName);

    /// <summary>The directory the runtime should load. A missing feed returns a non-existent
    /// child so the catalog loader treats it as an empty feed rather than an error.</summary>
    public static string ActiveDirectory(string dataRoot)
    {
        var (state, _) = ReadState(dataRoot);
        if (state?.Active is { } active)
        {
            // A valid state pointer that names a missing generation must not silently fall back
            // to the unversioned legacy feed: that would be an unrecorded pack rollback.
            return TryGeneration(dataRoot, active, out var generation)
                ? generation
                : Path.Combine(Root(dataRoot), ".empty");
        }

        var root = Root(dataRoot);
        return File.Exists(Path.Combine(root, "index.json"))
            && File.Exists(Path.Combine(root, "index.sig"))
            ? root
            : Path.Combine(root, ".empty");
    }

    /// <summary>The active generation id, or the digest of a legacy flat index. Null when no
    /// external feed is installed.</summary>
    public static string? ActiveGeneration(string dataRoot)
    {
        var (state, _) = ReadState(dataRoot);
        if (state?.Active is { } active)
            return TryGeneration(dataRoot, active, out _) ? active : null;

        var root = Root(dataRoot);
        var index = Path.Combine(root, "index.json");
        if (!File.Exists(index) || !File.Exists(Path.Combine(root, "index.sig")))
            return null;
        try
        {
            return Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(index)));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static (PackFeedState? State, string? Error) ReadState(string dataRoot)
    {
        var path = StatePath(dataRoot);
        if (!File.Exists(path))
            return (null, null);
        try
        {
            if (new FileInfo(path).Length > 64 * 1024)
                return (null, $"The feed state '{path}' is too large.");
            var state = JsonSerializer.Deserialize<PackFeedState>(
                File.ReadAllBytes(path), PackFeedJson.Options);
            if (state is null)
                return (null, $"The feed state '{path}' is empty.");
            if (state.Schema != 1)
                return (null, $"The feed state schema {state.Schema} is not 1.");
            if (state.Active is not null && !IsGenerationId(state.Active))
                return (null, "The feed state names an invalid active generation.");
            if (state.Previous is not null && !IsGenerationId(state.Previous))
                return (null, "The feed state names an invalid previous generation.");
            return (state, null);
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException
            or JsonException)
        {
            return (null, $"The feed state could not be read: {exception.Message}");
        }
    }

    public static bool TryGeneration(
        string dataRoot,
        string? generation,
        out string directory)
    {
        directory = string.Empty;
        if (generation is null || !IsGenerationId(generation))
            return false;
        var candidate = Path.Combine(GenerationsRoot(dataRoot), generation);
        if (!File.Exists(Path.Combine(candidate, "index.json"))
            || !File.Exists(Path.Combine(candidate, "index.sig")))
        {
            return false;
        }
        directory = candidate;
        return true;
    }

    public static bool IsGenerationId(string value) =>
        value.Length == 64
        && value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');
}

internal sealed record RecipeFeedGeneration(
    string Id,
    bool Active,
    bool Previous,
    int Packs,
    string? Error);

internal sealed record RecipeFeedCheckRow(
    string Id,
    string? Current,
    string? Candidate,
    string Action);

internal sealed record RecipeFeedCheck(
    bool CanApply,
    string Candidate,
    IReadOnlyList<RecipeFeedCheckRow> Rows,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<string> Errors);

internal sealed record RecipeFeedChange(
    bool Succeeded,
    string? Code,
    string Detail,
    string? Active,
    string? Previous,
    bool RestartRequired);

internal sealed class RecipeFeedException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

internal static class RecipeFeedCodes
{
    public const string Consent = "RECIPE_CONSENT";
    public const string WriteRefused = "RECIPE_FEED_WRITE_REFUSED";
    public const string Admission = "RECIPE_FEED_ADMISSION";
    public const string Invalid = "RECIPE_FEED_INVALID";
    public const string Signature = "RECIPE_FEED_SIGNATURE";
    public const string Downgrade = "RECIPE_FEED_DOWNGRADE";
    public const string NoPrevious = "RECIPE_FEED_NO_PREVIOUS";
    public const string Missing = "RECIPE_FEED_MISSING";
    public const string Network = "RECIPE_FEED_NETWORK";
}

/// <summary>Checks, installs and rolls back signed pack-feed generations. A generation is the
/// exact index bytes plus the pack files it names; the active pointer is written only after the
/// copied generation passes the same admission as a runtime load. Activation is restart-scoped
/// because the pack cards and commands are composed at module load.</summary>
internal sealed class RecipePackFeed
{
    private readonly string _dataRoot;
    private readonly IPackAdmission? _admission;
    private readonly HttpClient? _http;
    private readonly PackVocabulary _vocabulary;
    private readonly string? _legacyCacheDirectory;

    internal RecipePackFeed(
        string dataRoot,
        IPackAdmission? admission,
        PackVocabulary vocabulary,
        HttpClient? http = null,
        string? legacyCacheDirectory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        _dataRoot = Path.GetFullPath(dataRoot);
        _admission = admission;
        _http = http;
        _vocabulary = vocabulary ?? throw new ArgumentNullException(nameof(vocabulary));
        _legacyCacheDirectory = legacyCacheDirectory;
    }

    private const long MaxFeedBytes = 64L * 1024 * 1024;

    private static readonly ArchiveLimits FeedLimits = new()
    {
        MaxEntries = 4096,
        MaxEntryBytes = 16L * 1024 * 1024,
        MaxTotalBytes = 256L * 1024 * 1024,
    };

    public async Task<RecipeFeedCheck> CheckAsync(
        string source,
        bool allowNetwork = false,
        CancellationToken ct = default)
    {
        try
        {
            using var prepared = await PrepareAsync(source, allowNetwork, ct).ConfigureAwait(false);
            return Check(prepared);
        }
        catch (RecipeFeedException exception)
        {
            return FailedCheck(exception.Code, exception.Message);
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException
            or InvalidDataException
            or PathSafetyException)
        {
            return FailedCheck(RecipeFeedCodes.Invalid, exception.Message);
        }
    }

    public async Task<RecipeFeedChange> UpdateAsync(
        string source,
        bool allowWrite,
        bool yes,
        bool allowNetwork = false,
        CancellationToken ct = default)
    {
        if (!allowWrite)
        {
            return FailedChange(
                RecipeFeedCodes.WriteRefused,
                "Pack feed activation writes the launcher data directory; re-run with "
                + "--allow-write.");
        }
        if (!yes)
        {
            return FailedChange(
                RecipeFeedCodes.Consent,
                "Pack feed activation changes which signed packs load; re-run with --yes.");
        }

        try
        {
            using var prepared = await PrepareAsync(source, allowNetwork, ct).ConfigureAwait(false);
            var check = Check(prepared);
            if (!check.CanApply)
            {
                return FailedChange(
                    check.Errors.Any(error => error.Contains(
                        "down to", StringComparison.OrdinalIgnoreCase)
                        || error.Contains("removes external", StringComparison.OrdinalIgnoreCase))
                        ? RecipeFeedCodes.Downgrade
                        : RecipeFeedCodes.Invalid,
                    check.Errors.FirstOrDefault()
                    ?? "The candidate feed cannot be activated.");
            }

            var (state, stateError) = PackFeedLayout.ReadState(_dataRoot);
            if (stateError is not null)
                throw new RecipeFeedException(RecipeFeedCodes.Invalid, stateError);
            var current = EnsureCurrentGeneration(state);
            if (string.Equals(current, prepared.Id, StringComparison.Ordinal))
            {
                return new RecipeFeedChange(
                    true, null, "That feed generation is already active.",
                    prepared.Id, state?.Previous, RestartRequired: false);
            }

            CopyGeneration(prepared);
            var next = new PackFeedState(
                1,
                prepared.Id,
                current,
                DateTimeOffset.UtcNow.ToString("O"),
                SourceLabel(source));
            WriteState(next);
            return new RecipeFeedChange(
                true,
                null,
                $"Installed signed feed generation {prepared.Id[..12]}…; restart Rook to load it.",
                next.Active,
                next.Previous,
                RestartRequired: true);
        }
        catch (RecipeFeedException exception)
        {
            return FailedChange(exception.Code, exception.Message);
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException
            or InvalidDataException
            or PathSafetyException)
        {
            return FailedChange(RecipeFeedCodes.Invalid, exception.Message);
        }
    }

    public async Task<RecipeFeedChange> RollbackAsync(
        string? generation,
        bool allowWrite,
        bool yes,
        CancellationToken ct = default)
    {
        if (!allowWrite)
        {
            return FailedChange(
                RecipeFeedCodes.WriteRefused,
                "Pack feed rollback writes the launcher data directory; re-run with --allow-write.");
        }
        if (!yes)
        {
            return FailedChange(
                RecipeFeedCodes.Consent,
                "Pack feed rollback changes which signed packs load; re-run with --yes.");
        }

        var (state, stateError) = PackFeedLayout.ReadState(_dataRoot);
        if (stateError is not null)
            return FailedChange(RecipeFeedCodes.Invalid, stateError);
        var target = string.IsNullOrWhiteSpace(generation)
            ? state?.Previous
            : generation.Trim();
        if (target is null)
        {
            return FailedChange(
                RecipeFeedCodes.NoPrevious,
                "No previous feed generation is recorded; name a generation from `rl recipe packs "
                + "generations`.");
        }
        if (!PackFeedLayout.TryGeneration(_dataRoot, target, out var directory))
        {
            return FailedChange(
                RecipeFeedCodes.Missing,
                $"Feed generation '{target}' does not exist.");
        }
        if (_admission is null)
            return FailedChange(RecipeFeedCodes.Admission, AdmissionRefusal);
        try
        {
            var catalog = PackCatalog.LoadExternal(directory, _admission, _vocabulary);
            if (!catalog.IsTrusted || catalog.Errors.Count > 0)
            {
                return FailedChange(
                    RecipeFeedCodes.Signature,
                    catalog.Errors.FirstOrDefault()
                    ?? "The feed generation failed signature admission.");
            }
            if (string.Equals(state?.Active, target, StringComparison.Ordinal))
            {
                return new RecipeFeedChange(
                    true, null, "That feed generation is already active.",
                    target, state?.Previous, RestartRequired: false);
            }
            var next = new PackFeedState(
                1,
                target,
                state?.Active is { } current
                && PackFeedLayout.TryGeneration(_dataRoot, current, out _)
                    ? current
                    : null,
                DateTimeOffset.UtcNow.ToString("O"),
                "rollback");
            WriteState(next);
            return new RecipeFeedChange(
                true,
                null,
                $"Activated feed generation {target[..12]}…; restart Rook to load it.",
                next.Active,
                next.Previous,
                RestartRequired: true);
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException
            or InvalidDataException
            or PathSafetyException)
        {
            return FailedChange(RecipeFeedCodes.Invalid, exception.Message);
        }
    }

    public Task<IReadOnlyList<RecipeFeedGeneration>> ListAsync(
        CancellationToken ct = default)
    {
        var (state, stateError) = PackFeedLayout.ReadState(_dataRoot);
        var rows = new List<RecipeFeedGeneration>();
        var errors = new List<string>();
        if (stateError is not null)
            errors.Add(stateError);
        var generations = PackFeedLayout.GenerationsRoot(_dataRoot);
        if (Directory.Exists(generations))
        {
            string[] directories;
            try
            {
                directories = Directory.EnumerateDirectories(generations)
                    .OrderBy(path => path, StringComparer.Ordinal)
                    .ToArray();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                directories = [];
                errors.Add($"Feed generations could not be listed: {exception.Message}");
            }
            foreach (var directory in directories)
            {
                ct.ThrowIfCancellationRequested();
                var id = Path.GetFileName(directory);
                if (!PackFeedLayout.IsGenerationId(id))
                    continue;
                var catalog = _admission is null
                    ? null
                    : PackCatalog.LoadExternal(directory, _admission, _vocabulary);
                rows.Add(new RecipeFeedGeneration(
                    id,
                    string.Equals(state?.Active, id, StringComparison.Ordinal),
                    string.Equals(state?.Previous, id, StringComparison.Ordinal),
                    catalog?.Packs.Count ?? 0,
                    catalog?.Errors.FirstOrDefault()));
            }
        }

        var root = PackFeedLayout.Root(_dataRoot);
        if (File.Exists(Path.Combine(root, "index.json"))
            && File.Exists(Path.Combine(root, "index.sig"))
            && PackFeedLayout.ActiveGeneration(_dataRoot) is { } legacyId
            && rows.All(row => !string.Equals(row.Id, legacyId, StringComparison.Ordinal)))
        {
            var catalog = _admission is null
                ? null
                : PackCatalog.LoadExternal(root, _admission, _vocabulary);
            rows.Add(new RecipeFeedGeneration(
                legacyId,
                state?.Active is null,
                false,
                catalog?.Packs.Count ?? 0,
                catalog?.Errors.FirstOrDefault()));
        }

        if (state?.Active is { } active
            && rows.All(row => !string.Equals(row.Id, active, StringComparison.Ordinal)))
        {
            rows.Add(new RecipeFeedGeneration(
                active, true, false, 0, "the active generation directory is missing"));
        }
        foreach (var error in errors)
            rows.Add(new RecipeFeedGeneration(string.Empty, false, false, 0, error));
        return Task.FromResult<IReadOnlyList<RecipeFeedGeneration>>(
            rows.OrderByDescending(row => row.Active)
                .ThenByDescending(row => row.Previous)
                .ThenBy(row => row.Id, StringComparer.Ordinal)
                .ToArray());
    }

    private RecipeFeedCheck Check(PreparedFeed prepared)
    {
        var (_, stateError) = PackFeedLayout.ReadState(_dataRoot);
        var current = CurrentCatalog();
        var errors = new List<string>(prepared.Catalog.Errors);
        var warnings = new List<string>(current.Errors);
        if (stateError is not null)
            warnings.Add(stateError);
        if (!prepared.Catalog.IsTrusted && errors.Count == 0)
            errors.Add("The candidate feed is not admitted by a signed index.");

        var candidateIds = prepared.Catalog.Packs
            .Select(pack => pack.Id)
            .ToHashSet(StringComparer.Ordinal);
        var reserved = current.Packs
            .Where(pack => !candidateIds.Contains(pack.Id))
            .ToDictionary(pack => pack.Game.StorageKey, StringComparer.Ordinal);
        var rows = new List<RecipeFeedCheckRow>();
        foreach (var candidate in prepared.Catalog.Packs)
        {
            if (reserved.TryGetValue(candidate.Game.StorageKey, out var owner))
            {
                errors.Add(
                    $"Pack '{candidate.Id}' uses storage root '{candidate.Game.StorageKey}', "
                    + $"which is owned by '{owner.Id}'.");
            }

            var active = current.Find(candidate.Id);
            if (active is null)
            {
                rows.Add(new RecipeFeedCheckRow(
                    candidate.Id, null, candidate.Version, "new"));
                continue;
            }
            var order = PackCatalog.CompareVersions(candidate.Version, active.Version);
            if (order > 0)
            {
                rows.Add(new RecipeFeedCheckRow(
                    candidate.Id, active.Version, candidate.Version, "update"));
            }
            else if (order == 0)
            {
                rows.Add(new RecipeFeedCheckRow(
                    candidate.Id, active.Version, candidate.Version, "same"));
            }
            else if (active.External)
            {
                rows.Add(new RecipeFeedCheckRow(
                    candidate.Id, active.Version, candidate.Version, "downgrade"));
                errors.Add(
                    $"Pack '{candidate.Id}' would move from {active.Version} down to "
                    + $"{candidate.Version}; use rollback for a previous generation.");
            }
            else
            {
                rows.Add(new RecipeFeedCheckRow(
                    candidate.Id, active.Version, candidate.Version, "kept"));
                warnings.Add(
                    $"Pack '{candidate.Id}' candidate {candidate.Version} is below the embedded "
                    + $"{active.Version}; the embedded pack stays.");
            }
        }

        foreach (var active in current.Packs.Where(pack => pack.External))
        {
            if (candidateIds.Contains(active.Id))
                continue;
            rows.Add(new RecipeFeedCheckRow(
                active.Id, active.Version, null, "remove"));
            errors.Add(
                $"The candidate feed removes external pack '{active.Id}' at {active.Version}; "
                + "use rollback or keep the pack in the feed.");
        }

        return new RecipeFeedCheck(
            errors.Count == 0,
            prepared.Id,
            rows.OrderBy(row => row.Id, StringComparer.Ordinal).ToArray(),
            warnings.Distinct(StringComparer.Ordinal).ToArray(),
            errors);
    }

    private PackCatalog CurrentCatalog()
    {
        if (_admission is null)
            throw new RecipeFeedException(RecipeFeedCodes.Admission, AdmissionRefusal);
        var embedded = PackCatalog.LoadEmbedded(
            typeof(RecipesModule).Assembly, _vocabulary, _legacyCacheDirectory);
        var external = PackCatalog.LoadExternal(
            PackFeedLayout.ActiveDirectory(_dataRoot), _admission, _vocabulary);
        return PackCatalog.Combine(embedded, external);
    }

    private async Task<PreparedFeed> PrepareAsync(
        string source,
        bool allowNetwork,
        CancellationToken ct)
    {
        if (_admission is null)
            throw new RecipeFeedException(RecipeFeedCodes.Admission, AdmissionRefusal);
        if (string.IsNullOrWhiteSpace(source))
            throw new RecipeFeedException(RecipeFeedCodes.Invalid, "Name a feed directory, archive or HTTPS URL.");

        var trimmed = source.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            && uri.Scheme is "http" or "https")
        {
            return await PrepareRemoteAsync(uri, allowNetwork, ct).ConfigureAwait(false);
        }

        var path = Path.GetFullPath(trimmed);
        if (Directory.Exists(path))
            return PrepareDirectory(path);
        if (!File.Exists(path))
        {
            throw new RecipeFeedException(
                RecipeFeedCodes.Missing, $"Feed source '{path}' does not exist.");
        }
        return await PrepareArchiveAsync(path, ct).ConfigureAwait(false);
    }

    private async Task<PreparedFeed> PrepareRemoteAsync(
        Uri uri,
        bool allowNetwork,
        CancellationToken ct)
    {
        if (uri.Scheme != Uri.UriSchemeHttps)
            throw new RecipeFeedException(RecipeFeedCodes.Network, "A feed URL must use HTTPS.");
        if (!allowNetwork)
        {
            throw new RecipeFeedException(
                RecipeFeedCodes.Network,
                "Downloading a feed needs --allow-network; a local feed directory or archive "
                + "needs no network.");
        }
        if (_http is null)
            throw new RecipeFeedException(RecipeFeedCodes.Network, "This host has no HttpClient.");
        var staging = Path.Combine(
            PackFeedLayout.Root(_dataRoot),
            ".staging",
            Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(staging);
        try
        {
            var archive = Path.Combine(staging, "feed.tar.gz");
            await DownloadAsync(uri, archive, ct).ConfigureAwait(false);
            var extracted = Path.Combine(staging, "feed");
            await ExtractAsync(archive, extracted, ct).ConfigureAwait(false);
            var nested = Path.Combine(extracted, "recipe-packs");
            var root = File.Exists(Path.Combine(nested, "index.json"))
                ? nested
                : extracted;
            return PrepareDirectory(root) with { TemporaryRoot = staging };
        }
        catch
        {
            TryDelete(staging);
            throw;
        }
    }

    private async Task<PreparedFeed> PrepareArchiveAsync(
        string archive,
        CancellationToken ct)
    {
        var staging = Path.Combine(
            PackFeedLayout.Root(_dataRoot),
            ".staging",
            Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(staging);
        try
        {
            await ExtractAsync(archive, staging, ct).ConfigureAwait(false);
            var nested = Path.Combine(staging, "recipe-packs");
            var root = File.Exists(Path.Combine(nested, "index.json"))
                ? nested
                : staging;
            return PrepareDirectory(root) with { TemporaryRoot = staging };
        }
        catch
        {
            TryDelete(staging);
            throw;
        }
    }

    private async Task ExtractAsync(
        string archive,
        string destination,
        CancellationToken ct)
    {
        try
        {
            await Archives.ExtractAsync(archive, destination, FeedLimits, ct: ct)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException
            or InvalidDataException
            or PathSafetyException
            or ArchiveLimitException
            or ArchiveUnsupportedException)
        {
            throw new RecipeFeedException(
                RecipeFeedCodes.Invalid,
                $"The feed archive could not be read safely: {exception.Message}");
        }
    }

    private async Task DownloadAsync(
        Uri uri,
        string archive,
        CancellationToken ct)
    {
        try
        {
            using var response = await _http!
                .GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new RecipeFeedException(
                    RecipeFeedCodes.Network,
                    $"The feed download returned HTTP {(int)response.StatusCode}.");
            }
            var declared = response.Content.Headers.ContentLength;
            if (declared > MaxFeedBytes)
            {
                throw new RecipeFeedException(
                    RecipeFeedCodes.Invalid,
                    $"The feed archive is larger than {MaxFeedBytes} bytes.");
            }
            await using var input = await response.Content.ReadAsStreamAsync(ct)
                .ConfigureAwait(false);
            await using var output = new FileStream(
                archive,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                64 * 1024,
                useAsync: true);
            var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
            try
            {
                long total = 0;
                int read;
                while ((read = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    total += read;
                    if (total > MaxFeedBytes)
                    {
                        throw new RecipeFeedException(
                            RecipeFeedCodes.Invalid,
                            $"The feed archive is larger than {MaxFeedBytes} bytes.");
                    }
                    await output.WriteAsync(buffer.AsMemory(0, read), ct)
                        .ConfigureAwait(false);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
        catch (RecipeFeedException)
        {
            throw;
        }
        catch (Exception exception) when (exception is HttpRequestException
            or IOException
            or UnauthorizedAccessException)
        {
            throw new RecipeFeedException(
                RecipeFeedCodes.Network,
                $"The feed could not be downloaded: {exception.Message}");
        }
    }

    private PreparedFeed PrepareDirectory(string directory)
    {
        var indexPath = Path.Combine(directory, "index.json");
        var signaturePath = Path.Combine(directory, "index.sig");
        if (!File.Exists(indexPath) || !File.Exists(signaturePath))
        {
            throw new RecipeFeedException(
                RecipeFeedCodes.Invalid,
                $"Feed '{directory}' needs index.json and index.sig.");
        }
        var index = File.ReadAllBytes(indexPath);
        var signature = File.ReadAllBytes(signaturePath);
        PackIndex? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize<PackIndex>(
                Encoding.UTF8.GetString(index), PackIndexJson.Options);
        }
        catch (JsonException exception)
        {
            throw new RecipeFeedException(
                RecipeFeedCodes.Invalid,
                $"The feed index is not readable: {exception.Message}");
        }
        if (parsed is null)
            throw new RecipeFeedException(RecipeFeedCodes.Invalid, "The feed index is empty.");
        var validation = parsed.Validate(requireFile: true);
        if (validation.Count > 0)
        {
            throw new RecipeFeedException(
                RecipeFeedCodes.Invalid, "The feed index is invalid: " + string.Join("; ", validation));
        }
        var catalog = PackCatalog.LoadExternal(directory, _admission!, _vocabulary);
        if (!catalog.IsTrusted || catalog.Errors.Count > 0)
        {
            throw new RecipeFeedException(
                catalog.Errors.Any(error => error.Contains(
                    "signature", StringComparison.OrdinalIgnoreCase))
                    ? RecipeFeedCodes.Signature
                    : RecipeFeedCodes.Invalid,
                catalog.Errors.FirstOrDefault()
                ?? "The feed failed signature or pack admission.");
        }
        return new PreparedFeed(
            directory,
            index,
            signature,
            parsed,
            catalog,
            TemporaryRoot: null);
    }

    private string? EnsureCurrentGeneration(PackFeedState? state)
    {
        if (state?.Active is { } active)
        {
            if (PackFeedLayout.TryGeneration(_dataRoot, active, out _))
                return active;
            throw new RecipeFeedException(
                RecipeFeedCodes.Invalid,
                $"The active feed generation '{active}' is missing; restore its directory or "
                + "roll back to a recorded generation.");
        }

        var root = PackFeedLayout.Root(_dataRoot);
        if (!File.Exists(Path.Combine(root, "index.json"))
            || !File.Exists(Path.Combine(root, "index.sig")))
        {
            return null;
        }
        var legacy = PrepareDirectory(root);
        CopyGeneration(legacy);
        WriteState(new PackFeedState(
            1, legacy.Id, null, DateTimeOffset.UtcNow.ToString("O"), "legacy"));
        return legacy.Id;
    }

    private void CopyGeneration(PreparedFeed prepared)
    {
        var generations = PackFeedLayout.GenerationsRoot(_dataRoot);
        Directory.CreateDirectory(generations);
        var final = Path.Combine(generations, prepared.Id);
        if (Directory.Exists(final))
        {
            var existing = _admission is null
                ? null
                : PackCatalog.LoadExternal(final, _admission, _vocabulary);
            if (existing is null || !existing.IsTrusted || existing.Errors.Count > 0)
            {
                throw new RecipeFeedException(
                    RecipeFeedCodes.Invalid,
                    $"Feed generation '{prepared.Id}' already exists but does not pass admission.");
            }
            return;
        }

        var temporary = Path.Combine(
            generations, "." + prepared.Id + "." + Guid.NewGuid().ToString("n") + ".tmp");
        Directory.CreateDirectory(temporary);
        try
        {
            using (var set = new ConfinedFileSet(temporary))
            {
                set.Write("index.json", prepared.Index);
                set.Write("index.sig", prepared.Signature);
                foreach (var entry in prepared.Parsed.Packs!)
                {
                    set.Write(entry.File!, File.ReadAllBytes(
                        Path.Combine(prepared.Directory, entry.File!)));
                }
                set.Commit();
            }
            var validation = _admission is null
                ? null
                : PackCatalog.LoadExternal(temporary, _admission, _vocabulary);
            if (validation is null || !validation.IsTrusted || validation.Errors.Count > 0)
            {
                throw new RecipeFeedException(
                    RecipeFeedCodes.Signature,
                    validation?.Errors.FirstOrDefault()
                    ?? "The copied feed generation failed admission.");
            }
            Directory.Move(temporary, final);
        }
        catch
        {
            TryDelete(temporary);
            throw;
        }

    }

    private void WriteState(PackFeedState state)
    {
        var root = PackFeedLayout.Root(_dataRoot);
        Directory.CreateDirectory(root);
        AtomicFile.WriteJson(PackFeedLayout.StatePath(_dataRoot), state, PackFeedJson.Options);
    }

    private static string SourceLabel(string source)
    {
        var trimmed = source.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var name = Path.GetFileName(trimmed);
        return string.IsNullOrWhiteSpace(name) ? "feed" : name;
    }

    private static string AdmissionRefusal =>
        "This host does not verify pack feed signatures; install a launcher that exposes "
        + "IPackAdmission.";

    private static RecipeFeedCheck FailedCheck(string code, string message) =>
        new(false, string.Empty, [], [], [$"{code}: {message}"]);

    private static RecipeFeedChange FailedChange(string code, string detail) =>
        new(false, code, detail, null, null, RestartRequired: false);

    private static void TryDelete(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private sealed record PreparedFeed(
        string Directory,
        byte[] Index,
        byte[] Signature,
        PackIndex Parsed,
        PackCatalog Catalog,
        string? TemporaryRoot) : IDisposable
    {
        public string Id => Convert.ToHexStringLower(SHA256.HashData(Index));

        public void Dispose()
        {
            if (TemporaryRoot is not null)
                TryDelete(TemporaryRoot);
        }
    }
}

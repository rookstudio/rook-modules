using System.Globalization;
using System.Text;
using Re.Product;

namespace Re.Module.Library.Local;

/// <summary>The local library's private action surface. It is not mounted in navigation and exists
/// so the desktop can invoke the same local-recipe write path as <c>rl library add</c> through the
/// host's typed surface-exchange plan and consent rather than shelling out or parsing a command
/// string. The provider generates a valid unique id for each add and never replaces an existing
/// recipe; nothing is launched.</summary>
internal sealed class LocalLibrarySurfaceProvider(
    LibraryRecipeStore repository) : ISurfaceExchangeProvider
{
    internal const string SurfaceId = "library.local.games";
    internal const string AddAction = "add";
    internal const string NameOption = "name";
    internal const string ExecutableOption = "executable";
    internal const string RunnerOption = "runner";

    private const int MaxIdAttempts = 1000;
    private const int MaxIdLength = 64;

    private static readonly IReadOnlyDictionary<string, string> EmptyOptions =
        new Dictionary<string, string>(StringComparer.Ordinal);

    private static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> DeclaredExchanges =
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
        {
            [AddAction] = [SurfaceFormEffects.Write],
        };

    /// <inheritdoc />
    public IReadOnlyDictionary<string, IReadOnlyList<string>> Exchanges => DeclaredExchanges;

    /// <inheritdoc />
    public Task<ModuleSurface> ReadAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(new ModuleSurface(SurfaceId, "Local games", [])
        {
            Version = 1,
            Mounts = [],
        });
    }

    /// <inheritdoc />
    public Task<ModuleSurface> EditAsync(SurfaceEdit edit, CancellationToken ct = default) =>
        throw new NotSupportedException("The local library action surface is not a catalog.");

    /// <inheritdoc />
    public async Task<SurfaceExchangeResult> ExchangeAsync(
        SurfaceExchangeRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();
        if (!string.Equals(request.SurfaceId, SurfaceId, StringComparison.Ordinal))
        {
            throw new SurfaceEditException(
                SurfaceErrorCodes.SurfaceNotFound,
                "The exchange does not belong to this surface.");
        }
        if (!string.Equals(request.Action, AddAction, StringComparison.Ordinal))
        {
            throw new SurfaceEditException(
                "surface.exchange-unsupported",
                "This local library action is not supported.");
        }
        if (request.ItemId is not null || request.Input is not null || request.Revision is not null)
            throw Invalid("The add action takes only name, executable and runner options.");

        var options = request.Options ?? EmptyOptions;
        if (options.Count == 0)
            throw Invalid("A name and executable are required.");
        string? name = null;
        string? executable = null;
        string? runner = null;
        foreach (var pair in options)
        {
            switch (pair.Key)
            {
                case NameOption:
                    name = pair.Value;
                    break;
                case ExecutableOption:
                    executable = pair.Value;
                    break;
                case RunnerOption:
                    runner = pair.Value;
                    break;
                default:
                    throw Invalid("The add action received an unknown option.");
            }
        }
        if (string.IsNullOrWhiteSpace(name))
            throw Invalid("A display name is required.");
        if (string.IsNullOrWhiteSpace(executable))
            throw Invalid("An executable is required.");
        runner = string.IsNullOrWhiteSpace(runner) ? null : runner.Trim();

        var baseId = Slug(name);
        var existing = (await repository.ListAsync(ct).ConfigureAwait(false))
            .Select(game => game.Id)
            .ToHashSet(StringComparer.Ordinal);
        for (var attempt = 1; attempt <= MaxIdAttempts; attempt++)
        {
            var id = attempt == 1 ? baseId : WithSuffix(baseId, attempt);
            if (existing.Contains(id))
                continue;
            if (!LibraryOperations.TryCreateSurfaceGame(
                    id, name, executable, runner, out var game, out var error))
            {
                throw Invalid(error);
            }
            var added = await repository.AddAsync(game, ct).ConfigureAwait(false);
            if (added.Added)
                return new SurfaceExchangeResult(Output: added.Game!.Id);
            if (!string.Equals(added.Code, LocalGameErrors.Duplicate, StringComparison.Ordinal))
            {
                throw new SurfaceEditException(
                    added.Code ?? LocalGameErrors.Invalid,
                    added.Message ?? "The local game could not be added.");
            }
            existing.Add(id);
        }
        throw new SurfaceEditException(
            LocalGameErrors.Invalid,
            "A unique local game id could not be allocated.");
    }

    private static string Slug(string value)
    {
        var builder = new StringBuilder(MaxIdLength);
        foreach (var character in value.Trim())
        {
            if (char.IsAsciiLetterOrDigit(character))
            {
                if (builder.Length < MaxIdLength)
                    builder.Append(char.ToLowerInvariant(character));
            }
            else if (builder.Length > 0 && builder[^1] != '-' && builder.Length < MaxIdLength)
            {
                builder.Append('-');
            }
        }
        var slug = builder.ToString().Trim('-');
        return slug.Length == 0 ? "game" : slug;
    }

    private static string WithSuffix(string baseId, int suffix)
    {
        var token = "-" + suffix.ToString(CultureInfo.InvariantCulture);
        var keep = Math.Min(baseId.Length, MaxIdLength - token.Length);
        var prefix = baseId[..keep].TrimEnd('-', '.', '_');
        if (prefix.Length == 0)
            prefix = "game";
        return prefix + token;
    }

    private static SurfaceEditException Invalid(string message) =>
        new(LocalGameErrors.Invalid, message);
}

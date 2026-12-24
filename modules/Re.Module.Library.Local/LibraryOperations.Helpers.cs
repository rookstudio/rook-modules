using Re.Abi;
using Re.Application;
using Re.Application.Operations;
using Re.Module.Sdk;
using Re.Product;
using Re.Vocab.Core;

namespace Re.Module.Library.Local;

internal sealed partial class LibraryOperations
{
    private static bool IsValidId(string value) => LibraryText.IsValidId(value);

    /// <summary>Builds one default-profile recipe for the local surface add action using the same
    /// executable, runner and host compatibility rules as <c>library add</c>.</summary>
    internal static bool TryCreateSurfaceGame(
        string id,
        string name,
        string executable,
        string? runner,
        out LocalGame game,
        out string error)
    {
        game = null!;
        if (string.IsNullOrWhiteSpace(name))
        {
            error = "A display name is required.";
            return false;
        }
        if (!TryProfile(
                "default",
                "Default",
                executable,
                runner,
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                true,
                out var profile,
                out error))
        {
            return false;
        }
        game = new LocalGame(
            id,
            name.Trim(),
            Profiles: [profile],
            Metadata: new LocalGameMetadata(
                null, null, null, null, null, null, RookSource, null),
            AddedAt: DateTimeOffset.UtcNow);
        return true;
    }

    private static bool IsWineArch(string? value) =>
        value is "win32" or "win64";

    private static IReadOnlyDictionary<string, string>? OverridesOrNull(string? value)
    {
        var overrides = LibraryText.EnvironmentAssignments(value);
        return overrides.Count == 0 ? null : overrides;
    }

    private static string NormalizeRunner(string? runner) =>
        string.IsNullOrWhiteSpace(runner)
            || runner.Trim().Equals(LibraryRunner.Native, StringComparison.OrdinalIgnoreCase)
                ? LibraryRunner.Native
                : LibraryText.NormalizeProgram(runner.Trim());

    private static string? Optional(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? Text(string? value, string? fallback) =>
        value is null ? fallback : Optional(value);

    private static string? PathText(string? value, string? fallback) =>
        value is null ? fallback : PathOrNull(value);

    private static string? PathOrNull(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? null
            : Path.GetFullPath(LibraryText.ExpandPath(value));

    private static string? DirectoryPath(string? value) => PathOrNull(value);

    private static IReadOnlyList<string>? ListOrNull(string? value)
    {
        var values = LibraryText.List(value);
        return values.Count == 0 ? null : values;
    }

    private static bool Contains(IReadOnlyList<string>? values, string needle) =>
        values is not null
        && values.Any(value => value.Equals(needle.Trim(), StringComparison.OrdinalIgnoreCase));

    private static bool EqualsText(string? value, string needle) =>
        string.Equals(value?.Trim(), needle.Trim(), StringComparison.OrdinalIgnoreCase);

    private static PresentationView ProductPanel(
        string title,
        IReadOnlyList<ResultField> fields) =>
        ProductPresentation.Panel(title, fields);

    private static LocalGame ApplyOverlay(LocalGame game, LibraryOverlayEntry? user)
    {
        if (user is null)
            return game;
        var artwork = game.ArtworkOrEmpty;
        return game with
        {
            SortName = user.SortName ?? game.SortName,
            Categories = user.Categories ?? game.Categories,
            Tags = user.Tags ?? game.Tags,
            Favorite = user.Favorite ?? game.Favorite,
            Hidden = user.Hidden ?? game.Hidden,
            Notes = user.Notes ?? game.Notes,
            Artwork = new LocalGameArtwork(
                user.Artwork?.Logo ?? artwork.Logo,
                user.Artwork?.Cover ?? artwork.Cover,
                user.Artwork?.Banner ?? artwork.Banner,
                user.Artwork?.Hero ?? artwork.Hero,
                user.Artwork?.Icon ?? artwork.Icon),
        };
    }
}

/// <summary>Resolves an installed managed runner through the same compatibility point and
/// failure mapping used by <c>library.profile.set</c> and the local recipe authority.</summary>
internal static class ManagedRunnerResolution
{
    internal static async Task<(CompatibilityRunner? Runner, string? Code, string? Message)>
        ResolveAsync(
            ExtensionPointSlot<ICompatibilityRuntime>? compatibility,
            string? runnerId,
            CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(runnerId))
            return (null, null, null);
        if (compatibility is null)
        {
            return (null, ManagedRunnerErrors.NotFound,
                "The optional proton module is not installed; "
                + "install it or name a system runner with --runner.");
        }

        var status = compatibility.Status;
        if (status != ExtensionPointStatus.Ready)
        {
            var (code, message) = status switch
            {
                ExtensionPointStatus.Conflicted =>
                    (ManagedRunnerErrors.ProviderConflict,
                        "Several compatibility providers compete for the managed-runner slot; "
                        + "no runner can be selected. Remove one provider and retry."),
                ExtensionPointStatus.DeniedByTrust =>
                    (ManagedRunnerErrors.ProviderDenied,
                        "The compatibility provider is below the managed-runner point's trust "
                        + "minimum; no runner can be selected."),
                ExtensionPointStatus.Misconfigured =>
                    (ManagedRunnerErrors.ProviderMisconfigured,
                        "The compatibility provider is misconfigured; no runner can be selected."),
                _ => (ManagedRunnerErrors.ProviderFailed,
                    "The compatibility point is unavailable; no runner can be selected."),
            };
            return (null, code, message);
        }

        if (!compatibility.TryGetSingle(out Contribution<ICompatibilityRuntime>? contribution))
        {
            return (null, ManagedRunnerErrors.NotFound,
                "The optional proton module is not installed; "
                + "install it or name a system runner with --runner.");
        }

        CompatibilityRunner? managed;
        try
        {
            managed = await contribution.Value.FindRunnerAsync(runnerId.Trim(), ct)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return (null, ManagedRunnerErrors.ProviderFailed,
                "The compatibility provider failed while resolving a managed runner: "
                + exception.Message);
        }
        return managed is null
            ? (null, ManagedRunnerErrors.NotFound,
                $"No managed runner has id '{runnerId.Trim()}'. Run 'rl library runner list'.")
            : (managed, null, null);
    }
}

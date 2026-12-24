using System.Globalization;
using System.Text;
using Re.Product;
using Re.Vocab.Core;

namespace Re.Module.Proton.Compatibility;

/// <summary>Builds and validates the reviewed per-profile Rook runner selector. Choices are
/// generated only from installed managed runners and the profile's own current state; the
/// provider never accepts an executable, path, argument string or arbitrary runner id. The
/// revision binds the profile and managed-runner identities so concurrent changes are stale.</summary>
internal static class ProtonRookProfileForm
{
    internal const string RunnerFieldName = "runner";
    internal const string DefaultChoice = "Default";
    internal const string SubmitLabel = "Apply runner";
    internal const string WriteEffect = SurfaceFormEffects.Write;
    private const string InvalidChoiceMessage =
        "Choose the default runner or one of the installed Rook runners.";
    private const string RevisionSchema = "proton-rook-profile-form-v1";

    internal sealed record State(
        SurfaceForm Form,
        string Revision,
        IReadOnlyList<ProtonFormChoice> Choices,
        string DefaultChoice,
        string? CurrentRunnerId)
    {
        internal ProtonFormChoice? Find(string? value) => ProtonSurfaceForm.Find(Choices, value);
    }

    internal static string? NormalizeRunnerId(string? runnerId) =>
        string.IsNullOrWhiteSpace(runnerId) ? null : runnerId.Trim();

    internal static State? Create(
        string itemId,
        LocalGame game,
        LocalLaunchProfile profile,
        IReadOnlyList<ManagedRunner> runners,
        IReadOnlyDictionary<string, string> runnerTitles,
        string? runnersRoot)
    {
        if (string.IsNullOrWhiteSpace(itemId)
            || string.IsNullOrWhiteSpace(game.Id)
            || string.IsNullOrWhiteSpace(profile.Id))
        {
            return null;
        }

        var choices = new List<ProtonFormChoice>(runners.Count + 2)
        {
            new(DefaultChoice, null, UnavailableCurrent: false, "default"),
        };
        var usedLabels = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            DefaultChoice,
        };
        var usedRunnerIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var runner in runners)
        {
            if (choices.Count >= 127)
                break;
            var runnerId = NormalizeRunnerId(runner.Id);
            if (runnerId is null
                || !ProtonDiscovery.IsSafeMappingName(runnerId)
                || !usedRunnerIds.Add(runnerId))
            {
                continue;
            }

            var title = runnerTitles.TryGetValue(runnerId, out var known) ? known : runnerId;
            var label = ProtonSurfaceForm.UniqueToolLabel(title, runnerId, usedLabels);
            choices.Add(new ProtonFormChoice(
                label,
                runnerId,
                UnavailableCurrent: false,
                RunnerFingerprint(runner, runnersRoot)));
        }

        var currentRunnerId = NormalizeRunnerId(profile.RunnerId);
        string defaultChoice;
        if (currentRunnerId is null)
        {
            defaultChoice = DefaultChoice;
        }
        else
        {
            var existing = choices.FirstOrDefault(choice =>
                !choice.UnavailableCurrent
                && choice.Value is not null
                && string.Equals(choice.Value, currentRunnerId, StringComparison.Ordinal));
            if (existing is not null)
            {
                defaultChoice = existing.Label;
            }
            else
            {
                var label = ProtonSurfaceForm.UniqueCurrentLabel(
                    currentRunnerId,
                    "Current runner (not installed)",
                    usedLabels);
                choices.Add(new ProtonFormChoice(
                    label,
                    currentRunnerId,
                    UnavailableCurrent: true,
                    "current"));
                defaultChoice = label;
            }
        }

        var revision = ComputeRevision(
            itemId,
            game,
            profile,
            currentRunnerId,
            choices,
            defaultChoice);
        var fields = new List<SettingField>(1)
        {
            new(
                RunnerFieldName,
                "enum",
                "Runner",
                defaultChoice,
                choices.Select(choice => choice.Label).ToArray(),
                ReadOnly: false),
        };
        var form = new SurfaceForm(fields, SubmitLabel, revision, [WriteEffect]);
        return new State(form, revision, choices, defaultChoice, currentRunnerId);
    }

    internal static bool TryReadValue(
        IReadOnlyDictionary<string, string>? values,
        State state,
        out string value,
        out string? error) =>
        ProtonSurfaceForm.TryReadSingleChoice(
            values,
            RunnerFieldName,
            state.Choices,
            InvalidChoiceMessage,
            out value,
            out error);

    private static string ComputeRevision(
        string itemId,
        LocalGame game,
        LocalLaunchProfile profile,
        string? currentRunnerId,
        IReadOnlyList<ProtonFormChoice> choices,
        string defaultChoice)
    {
        var builder = new StringBuilder(512);
        ProtonSurfaceForm.Append(builder, RevisionSchema);
        ProtonSurfaceForm.Append(builder, ProtonSurfaceProvider.SurfaceId);
        ProtonSurfaceForm.Append(builder, itemId);
        ProtonSurfaceForm.Append(builder, game.Id);
        ProtonSurfaceForm.Append(builder, profile.Id);
        ProtonSurfaceForm.Append(builder, profile.Name);
        ProtonSurfaceForm.Append(builder, profile.Executable);
        ProtonSurfaceForm.Append(builder, profile.Runner);
        ProtonSurfaceForm.Append(builder, profile.RunnerKind);
        ProtonSurfaceForm.Append(builder, profile.RunnerArguments ?? string.Empty);
        ProtonSurfaceForm.Append(builder, currentRunnerId ?? string.Empty);
        ProtonSurfaceForm.Append(builder, defaultChoice);
        ProtonSurfaceForm.Append(
            builder,
            choices.Count.ToString(CultureInfo.InvariantCulture));
        foreach (var choice in choices)
        {
            ProtonSurfaceForm.Append(builder, choice.Label);
            ProtonSurfaceForm.Append(builder, choice.Value ?? string.Empty);
            ProtonSurfaceForm.Append(builder, choice.UnavailableCurrent ? "unavailable" : "available");
            ProtonSurfaceForm.Append(builder, choice.Fingerprint);
        }

        return ProtonSurfaceForm.Digest(builder);
    }

    private static string RunnerFingerprint(ManagedRunner runner, string? runnersRoot) =>
        RookRunnerIdentity.ToolRevision(runner, runnersRoot);
}

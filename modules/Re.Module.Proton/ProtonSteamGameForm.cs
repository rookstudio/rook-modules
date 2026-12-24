using System.Globalization;
using System.Text;
using Re.Product;
using Re.Vocab.Core;

namespace Re.Module.Proton;

/// <summary>Builds and validates the reviewed per-game Steam compatibility-tool selector. The
/// form carries only a closed enum over locally discovered tools and Steam's default; no launch
/// option string, path or free-form token ever reaches the provider. The revision is a digest of
/// the live mapping and tool identities, so a changed mapping or tool set is refused as stale.</summary>
internal static class ProtonSteamGameForm
{
    internal const string SteamGameIdPrefix = "steam:";
    internal const string ToolFieldName = "tool";
    internal const string DefaultChoice = "Default";
    internal const string SubmitLabel = "Apply mapping";
    internal const string WriteEffect = SurfaceFormEffects.Write;
    private const string InvalidChoiceMessage =
        "Choose Steam default or one of the installed compatibility tools.";
    private const string RevisionSchema = "proton-steam-game-form-v1";

    internal sealed record State(
        SurfaceForm Form,
        string Revision,
        IReadOnlyList<ProtonFormChoice> Choices,
        string DefaultChoice)
    {
        internal ProtonFormChoice? Find(string? value) => ProtonSurfaceForm.Find(Choices, value);
    }

    internal static string SteamGameItemId(uint appId) =>
        ProtonSurfaceProvider.GameItemPrefix + appId.ToString(CultureInfo.InvariantCulture);

    internal static string SteamGameId(uint appId) =>
        SteamGameIdPrefix + appId.ToString(CultureInfo.InvariantCulture);

    internal static bool TryParseGameItemId(string? itemId, out uint appId)
    {
        appId = 0;
        if (string.IsNullOrEmpty(itemId)
            || !itemId.StartsWith(ProtonSurfaceProvider.GameItemPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        var token = itemId[ProtonSurfaceProvider.GameItemPrefix.Length..];
        if (token.Length is 0 or > 10
            || (token.Length > 1 && token[0] == '0')
            || !uint.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out appId)
            || appId == 0)
        {
            return false;
        }

        return string.Equals(
            itemId,
            SteamGameItemId(appId),
            StringComparison.Ordinal);
    }

    internal static State Create(
        ProtonSurfaceProvider.ProtonToolRowSet toolRows,
        ProtonSteamSnapshot snapshot,
        ProtonGameView game)
    {
        var choices = new List<ProtonFormChoice>(toolRows.Rows.Count + 2)
        {
            new(DefaultChoice, null, UnavailableCurrent: false, "default"),
        };
        var usedLabels = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            DefaultChoice,
        };
        var usedMappings = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in toolRows.Rows)
        {
            var mappingName = row.Tool.MappingName;
            if (!ProtonDiscovery.IsSafeMappingName(mappingName)
                || !usedMappings.Add(mappingName))
            {
                continue;
            }

            var label = ProtonSurfaceForm.UniqueToolLabel(row.Title, mappingName, usedLabels);
            choices.Add(new ProtonFormChoice(
                label,
                mappingName,
                UnavailableCurrent: false,
                ToolFingerprint(row.Tool)));
        }

        var perAppCurrent = game.Global || string.IsNullOrWhiteSpace(game.CompatTool)
            ? null
            : game.CompatTool;
        string defaultChoice;
        if (perAppCurrent is null)
        {
            defaultChoice = DefaultChoice;
        }
        else
        {
            var existing = choices.FirstOrDefault(choice =>
                !choice.UnavailableCurrent
                && choice.Value is not null
                && string.Equals(choice.Value, perAppCurrent, StringComparison.Ordinal));
            if (existing is not null)
            {
                defaultChoice = existing.Label;
            }
            else
            {
                var label = ProtonSurfaceForm.UniqueCurrentLabel(
                    perAppCurrent,
                    "Current mapping (not installed)",
                    usedLabels);
                choices.Add(new ProtonFormChoice(
                    label,
                    perAppCurrent,
                    UnavailableCurrent: true,
                    "current"));
                defaultChoice = label;
            }
        }

        var revision = ComputeRevision(snapshot, game, choices, defaultChoice);
        var fields = new List<SettingField>(1)
        {
            new(
                ToolFieldName,
                "enum",
                "Compatibility tool",
                defaultChoice,
                choices.Select(choice => choice.Label).ToArray(),
                ReadOnly: false),
        };
        var form = new SurfaceForm(fields, SubmitLabel, revision, [WriteEffect]);
        return new State(form, revision, choices, defaultChoice);
    }

    internal static bool TryReadValue(
        IReadOnlyDictionary<string, string>? values,
        State state,
        out string value,
        out string? error) =>
        ProtonSurfaceForm.TryReadSingleChoice(
            values,
            ToolFieldName,
            state.Choices,
            InvalidChoiceMessage,
            out value,
            out error);

    private static string ComputeRevision(
        ProtonSteamSnapshot snapshot,
        ProtonGameView game,
        IReadOnlyList<ProtonFormChoice> choices,
        string defaultChoice)
    {
        var builder = new StringBuilder(512);
        ProtonSurfaceForm.Append(builder, RevisionSchema);
        ProtonSurfaceForm.Append(builder, ProtonSurfaceProvider.SurfaceId);
        ProtonSurfaceForm.Append(builder, SteamGameItemId(game.AppId));
        ProtonSurfaceForm.Append(builder, snapshot.SteamRoot ?? string.Empty);
        ProtonSurfaceForm.Append(builder, snapshot.GlobalTool ?? string.Empty);
        ProtonSurfaceForm.Append(builder, game.Global ? "global" : "per-app");
        ProtonSurfaceForm.Append(builder, game.CompatTool ?? string.Empty);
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

    private static string ToolFingerprint(ProtonToolView tool)
    {
        var builder = new StringBuilder(256);
        ProtonSurfaceForm.Append(builder, "proton-steam-tool-v1");
        ProtonSurfaceForm.Append(builder, tool.Folder);
        ProtonSurfaceForm.Append(builder, tool.MappingName);
        ProtonSurfaceForm.Append(builder, tool.Source);
        ProtonSurfaceForm.Append(builder, tool.Name);
        ProtonSurfaceForm.Append(builder, tool.DisplayName ?? string.Empty);
        ProtonSurfaceForm.Append(builder, tool.Path ?? string.Empty);
        ProtonSurfaceForm.Append(builder, tool.Managed ? "managed" : "external");
        ProtonSurfaceForm.Append(builder, tool.ManagedId ?? string.Empty);
        return builder.ToString();
    }
}

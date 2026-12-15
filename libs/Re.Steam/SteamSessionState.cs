namespace Re.Steam;
using Re.GameKit;

/// <summary>Local evidence of the last remembered Steam login. It is deliberately not called
/// "current account": Steam's local files do not prove which account is active now or whether that
/// account owns an app.</summary>
public sealed record SteamSessionState(
    bool Known,
    string? AccountId,
    string? AccountName,
    string? PersonaName,
    DateTimeOffset? LastLogin,
    string Detail)
{
    /// <summary>No local login evidence is available.</summary>
    public static SteamSessionState Unknown(string detail) =>
        new(false, null, null, null, null, detail);
}

/// <summary>Reads <c>config/loginusers.vdf</c> without credentials, network access or writing to
/// Steam. <see cref="Inspect"/> is an explicit identity read for callers that need the remembered
/// name; the product path uses <see cref="SteamEnvironment.Session"/>, which does not read it.
/// The most recent remembered login is evidence only; ownership remains unknown.</summary>
public static class SteamSessionProbe
{
    /// <summary>Inspects the Steam client root and reads the remembered account identity. A missing
    /// or unreadable file is an unknown state, not an error that breaks the game status.</summary>
    public static SteamSessionState Inspect(string root)
    {
        if (string.IsNullOrWhiteSpace(root))
            return SteamSessionState.Unknown("Steam root is unknown.");

        var file = Path.Combine(root, "config", "loginusers.vdf");
        if (!File.Exists(file))
            return SteamSessionState.Unknown("Steam has no remembered-login file.");

        try
        {
            var document = ValveKeyValues.Parse(RegularFile.ReadAllText(file));
            var users = ValveKeyValues.Object(document, "users") ?? document;
            var candidates = new List<Candidate>();
            foreach (var (id, value) in users)
            {
                if (value is not IReadOnlyDictionary<string, object> user)
                    continue;
                var timestamp = ParseTimestamp(
                    ValveKeyValues.String(user, "timestamp"));
                candidates.Add(new Candidate(
                    id,
                    ValveKeyValues.String(user, "AccountName"),
                    ValveKeyValues.String(user, "PersonaName"),
                    timestamp,
                    ValveKeyValues.String(user, "MostRecent") == "1"
                        || ValveKeyValues.String(user, "AutoLogin") == "1"));
            }

            var selected = candidates
                .OrderByDescending(candidate => candidate.LastLogin)
                .ThenByDescending(candidate => candidate.MostRecent)
                .FirstOrDefault();
            if (selected is null)
                return SteamSessionState.Unknown("Steam has no remembered login.");

            var persona = string.IsNullOrWhiteSpace(selected.PersonaName)
                ? selected.AccountName ?? selected.AccountId
                : selected.PersonaName;
            var account = string.IsNullOrWhiteSpace(selected.AccountName)
                ? selected.AccountId
                : selected.AccountName;
            return new SteamSessionState(
                true,
                selected.AccountId,
                selected.AccountName,
                selected.PersonaName,
                selected.LastLogin,
                $"Last Steam login: {persona} ({account}). Current session and ownership remain "
                + "unverified.");
        }
        catch (Exception exception) when (exception is
            IOException or UnauthorizedAccessException or FormatException)
        {
            return SteamSessionState.Unknown(
                "Steam's remembered-login file is unreadable; current session remains unknown.");
        }
    }

    /// <summary>Checks for remembered-login evidence without reading account names, SteamID or
    /// timestamps. The product surface only needs to know that a login is remembered; identity is
    /// personal data and is not required to launch or install.</summary>
    internal static SteamSessionState InspectWithoutIdentity(string root)
    {
        if (string.IsNullOrWhiteSpace(root))
            return SteamSessionState.Unknown("Steam root is unknown.");
        var file = Path.Combine(root, "config", "loginusers.vdf");
        return File.Exists(file)
            ? new SteamSessionState(
                true, null, null, null, null,
                "A remembered Steam login exists; identity is not read.")
            : SteamSessionState.Unknown("Steam has no remembered-login file.");
    }

    private static DateTimeOffset? ParseTimestamp(string? value)
    {
        if (!long.TryParse(value, out var seconds))
            return null;
        try
        {
            return DateTimeOffset.FromUnixTimeSeconds(seconds);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private sealed record Candidate(
        string AccountId,
        string? AccountName,
        string? PersonaName,
        DateTimeOffset? LastLogin,
        bool MostRecent);
}

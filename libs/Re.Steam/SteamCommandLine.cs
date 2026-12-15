using Re.GameKit;

namespace Re.Steam;

/// <summary>Splits the quoted argument string a person types after <c>--args</c>. Steam receives
/// the resulting values as separate process arguments, so quotes and backslashes never reach the
/// client as shell syntax.</summary>
public static class SteamCommandLine
{
    /// <summary>Splits a shell-like fragment into process argument tokens.</summary>
    public static IReadOnlyList<string> Split(string? text) => CommandLine.Split(text);
}

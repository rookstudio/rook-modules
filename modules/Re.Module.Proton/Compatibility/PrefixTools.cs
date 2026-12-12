using Re.Module.Sdk;

namespace Re.Module.Proton.Compatibility;

/// <summary>Prefix-tool discovery and validation shared by commands and the doctor. It never
/// starts a process; command handlers own consent and execution.</summary>
internal static class PrefixTools
{
    internal static string? FindWinetricks(ModuleOptions options)
    {
        var configured = options.Setting("RL_WINETRICKS");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            var path = LibraryText.NormalizeProgram(configured);
            return LibraryRunner.FindProgram(path);
        }

        return LibraryRunner.FindProgram("winetricks");
    }

    internal static (string Code, string Message)? Validate(
        LocalLaunchProfile profile,
        bool requireWine)
    {
        var kind = LibraryRunner.Kind(profile);
        if (kind is not (LibraryRunnerKinds.Wine or LibraryRunnerKinds.Proton))
        {
            return (
                LocalGameErrors.ToolUnsupported,
                "Prefix tools require a wine or proton profile.");
        }

        if (requireWine && kind != LibraryRunnerKinds.Wine)
        {
            return (
                LocalGameErrors.ToolUnsupported,
                "winetricks requires a wine profile; select a wine runner for this profile.");
        }

        if (string.IsNullOrWhiteSpace(profile.Prefix))
        {
            return (
                LocalGameErrors.PrefixMissing,
                "The selected profile has no prefix. Set --prefix first.");
        }

        if (!Directory.Exists(profile.Prefix))
        {
            return (
                LocalGameErrors.PrefixMissing,
                $"The prefix directory does not exist: {profile.Prefix}.");
        }

        if (!File.Exists(Path.Combine(profile.Prefix, "system.reg")))
        {
            return (
                LocalGameErrors.PrefixNotInitialized,
                $"The prefix is not initialized: {profile.Prefix}. Run 'rl library prefix init' first.");
        }

        if (!LibraryRunner.ToolRunnerAvailable(profile))
        {
            return (
                LocalGameErrors.RunnerMissing,
                $"Runner not found: {LibraryRunner.RunnerFor(kind, profile.Runner)}.");
        }

        return null;
    }
}

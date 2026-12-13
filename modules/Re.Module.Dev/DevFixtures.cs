
namespace Re.Module.Dev;

internal static class DevFixtures
{
    public const string ModuleId = "dev.fixture";
    public const string FakeGame = "fake-game";
    public const string ManifestFile = "module.json";

    public static IReadOnlyList<string> Available => [FakeGame];

    public static bool TryNormalize(string name, out string normalized)
    {
        normalized = name.Trim().ToLowerInvariant();
        if (normalized is "game" or "fixture" or "fake")
            normalized = FakeGame;
        return normalized == FakeGame;
    }

    public static string ModuleRoot(string productData) =>
        Path.Combine(productData, "user-modules", ModuleId);

    public static bool IsInstalled(string productData) =>
        File.Exists(Path.Combine(ModuleRoot(productData), ManifestFile));

    /// <summary>Copies the installed fixture module into a temporary RL_MODULES root. Returns
    /// false when no fixture is installed or the root already owns the fixture id.</summary>
    public static bool CopyInstalled(string productData, string modules, string targetId)
    {
        if (string.Equals(targetId, ModuleId, StringComparison.Ordinal))
            return false;
        var source = ModuleRoot(productData);
        if (!File.Exists(Path.Combine(source, ManifestFile)))
            return false;
        var destination = Path.Combine(modules, ModuleId);
        if (Directory.Exists(destination))
            return true;
        DevWorkspace.CopyDirectory(source, destination);
        return true;
    }
}

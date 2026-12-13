namespace Re.Module.Library.Runtime;

/// <summary>Native per-user roots for library data, configuration and caches. A library record is
/// independent of the game files, so it must not inherit a Linux-only XDG layout on Windows or
/// macOS. The paths are computed, never created, and an explicit library setting still wins.</summary>
public static class LibraryPaths
{
    public static string DataHome => Resolve(
        "XDG_DATA_HOME",
        () => Path.Combine(Home, ".local", "share"),
        windows: () => LocalApplicationData,
        macOS: () => Path.Combine(Home, "Library", "Application Support"));

    public static string ConfigHome => Resolve(
        "XDG_CONFIG_HOME",
        () => Path.Combine(Home, ".config"),
        windows: () => ApplicationData,
        macOS: () => Path.Combine(Home, "Library", "Application Support"));

    public static string CacheHome => Resolve(
        "XDG_CACHE_HOME",
        () => Path.Combine(Home, ".cache"),
        windows: () => LocalApplicationData,
        macOS: () => Path.Combine(Home, "Library", "Caches"));

    public static string RookData(params string[] segments) => Combine(DataHome, "rook", segments);

    public static string RookCache(params string[] segments) => Combine(CacheHome, "rook", segments);

    private static string Resolve(
        string xdgVariable,
        Func<string> linux,
        Func<string> windows,
        Func<string> macOS)
    {
        if (OperatingSystem.IsWindows())
            return NonEmpty(windows(), linux);
        if (OperatingSystem.IsMacOS())
            return NonEmpty(macOS(), linux);
        var configured = Environment.GetEnvironmentVariable(xdgVariable);
        return string.IsNullOrWhiteSpace(configured)
            ? FullPath(linux())
            : FullPath(configured);
    }

    private static string NonEmpty(string value, Func<string> fallback) =>
        string.IsNullOrWhiteSpace(value) ? FullPath(fallback()) : FullPath(value);

    private static string Combine(string root, string app, params string[] segments)
    {
        var values = new List<string>(segments.Length + 2) { root, app };
        values.AddRange(segments);
        return Path.Combine(values.ToArray());
    }

    private static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    private static string ApplicationData =>
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

    private static string LocalApplicationData =>
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    private static string FullPath(string value)
    {
        try
        {
            return Path.GetFullPath(value);
        }
        catch (Exception exception) when (exception is
            ArgumentException or NotSupportedException or PathTooLongException)
        {
            return value;
        }
    }
}

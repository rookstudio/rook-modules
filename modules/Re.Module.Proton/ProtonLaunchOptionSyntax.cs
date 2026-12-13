using System.Text;

namespace Re.Module.Proton;

/// <summary>Parses and edits Steam's shell-like launch-option string without invoking a shell.
/// Tokens are classified so a caller can see environment assignments, wrappers, game arguments
/// and the <c>%command%</c> placeholder. Unknown values are preserved, never rewritten by a
/// tokenizer accident.</summary>
internal static class ProtonLaunchOptionSyntax
{
    private static readonly IReadOnlyDictionary<string, string> KnownOptions =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["PROTON_LOG"] = "Write a Proton debug log.",
            ["PROTON_LOG_DIR"] = "Directory for Proton logs.",
            ["PROTON_USE_WINED3D"] = "Use WineD3D instead of DXVK.",
            ["PROTON_NO_ESYNC"] = "Disable esync.",
            ["PROTON_NO_FSYNC"] = "Disable fsync.",
            ["PROTON_ENABLE_NVAPI"] = "Enable NVIDIA API support.",
            ["PROTON_DISABLE_NVAPI"] = "Disable NVIDIA API support.",
            ["PROTON_ENABLE_HDR"] = "Enable HDR support.",
            ["PROTON_FORCE_LARGE_ADDRESS_AWARE"] = "Force large-address-aware.",
            ["PROTON_USE_SECCOMP"] = "Enable seccomp.",
            ["PROTON_USE_XALIA"] = "Enable Xalia gamepad navigation.",
            ["PROTON_PREFER_SDL"] = "Prefer SDL input.",
            ["PROTON_SET_GAME_DRIVE"] = "Expose the game as a drive.",
            ["PROTON_VIDEO_MEMORY_SIZE"] = "Override reported video memory.",
            ["DXVK_HUD"] = "Show the DXVK HUD.",
            ["DXVK_FRAME_RATE"] = "Limit the DXVK frame rate.",
            ["DXVK_CONFIG_FILE"] = "Load a DXVK configuration file.",
            ["VKD3D_CONFIG"] = "Set VKD3D-Proton options.",
            ["VKD3D_DEBUG"] = "Enable VKD3D-Proton debug output.",
            ["MANGOHUD"] = "Enable MangoHud.",
            ["MANGOHUD_CONFIG"] = "Set MangoHud options.",
            ["GAMESCOPE"] = "Pass Gamescope options.",
        };

    private static readonly IReadOnlyDictionary<string, string> KnownWrappers =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["gamemoderun"] = "Run through GameMode.",
            ["mangohud"] = "Run through MangoHud.",
            ["gamescope"] = "Run through Gamescope.",
            ["primusrun"] = "Run through PRIME.",
            ["optirun"] = "Run through Bumblebee.",
            ["env"] = "Set environment assignments.",
        };

    private static readonly IReadOnlyDictionary<string, string> KnownArguments =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["-novid"] = "Skip the intro video.",
            ["-dx11"] = "Request Direct3D 11.",
            ["-dx12"] = "Request Direct3D 12.",
            ["-vulkan"] = "Request Vulkan.",
            ["-force-vulkan"] = "Force Vulkan.",
            ["+exec"] = "Load a console configuration.",
        };

    internal static IReadOnlyList<ProtonLaunchOptionToken> Tokenize(string? options)
    {
        var tokens = new List<ProtonLaunchOptionToken>();
        foreach (var token in Split(options))
        {
            var (kind, key, value, known, description) = Classify(token);
            tokens.Add(new ProtonLaunchOptionToken(
                token, kind, key, value, known, description));
        }
        return tokens;
    }

    internal static (IReadOnlyList<ProtonLaunchOptionToken> Tokens, IReadOnlyList<string> Warnings)
        Analyze(string? options)
    {
        IReadOnlyList<ProtonLaunchOptionToken> tokens;
        try
        {
            tokens = Tokenize(options);
        }
        catch (InvalidOperationException exception)
        {
            return ([], [exception.Message]);
        }

        var warnings = new List<string>();
        var commandCount = tokens.Count(token => token.Kind == "command");
        if (commandCount > 1)
            warnings.Add("The %command% placeholder appears more than once.");
        var seenCommand = false;
        foreach (var token in tokens)
        {
            if (token.Kind == "command")
            {
                seenCommand = true;
                continue;
            }
            if (seenCommand && token.Kind == "environment")
            {
                warnings.Add(
                    $"'{token.Key}' follows %command% and will be passed to the game, not Proton.");
            }
        }
        return (tokens, warnings);
    }

    internal static string? CommandPreview(string? options)
    {
        if (string.IsNullOrWhiteSpace(options))
            return "%command%";
        return options.Contains("%command%", StringComparison.Ordinal)
            ? options.Replace("%command%", "<game>", StringComparison.Ordinal)
            : options.Trim() + " <game>";
    }

    /// <summary>Adds or replaces environment assignments and removes named assignments while
    /// preserving every unrelated token. New assignments are placed before <c>%command%</c>
    /// when it exists, otherwise at the front of the option string.</summary>
    internal static string? Edit(string? current, string? set, string? unset)
    {
        var assignments = ParseAssignments(set);
        var removals = ParseKeys(unset);
        if (assignments.Count == 0 && removals.Count == 0)
            return string.IsNullOrWhiteSpace(current) ? null : current.Trim();

        var tokens = SplitTokens(current);
        var next = new List<string>();
        var commandIndex = -1;
        foreach (var token in tokens)
        {
            var parsed = Classify(token.Value);
            if (parsed.Kind == "environment"
                && (removals.Contains(parsed.Key!)
                    || assignments.Any(item =>
                        item.Key.Equals(parsed.Key, StringComparison.Ordinal))))
            {
                continue;
            }
            if (commandIndex < 0 && parsed.Kind == "command")
                commandIndex = next.Count;
            next.Add(token.Raw);
        }

        var insertion = assignments.Select(item => item.Key + "=" + Quote(item.Value)).ToList();
        if (commandIndex >= 0)
            next.InsertRange(commandIndex, insertion);
        else
            next.InsertRange(0, insertion);

        return next.Count == 0 ? null : string.Join(" ", next);
    }

    private static (string Kind, string? Key, string? Value, bool Known, string? Description)
        Classify(string token)
    {
        if (token == "%command%")
            return ("command", null, null, true, "Steam expands this to the game command.");
        var equals = token.IndexOf('=');
        if (equals > 0)
        {
            var key = token[..equals];
            if (IsKey(key))
            {
                var value = token[(equals + 1)..];
                return ("environment", key, value,
                    KnownOptions.TryGetValue(key, out var description), description);
            }
        }
        if (KnownWrappers.TryGetValue(token, out var wrapper))
            return ("wrapper", null, null, true, wrapper);
        if (KnownArguments.TryGetValue(token, out var argument))
            return ("argument", null, null, true, argument);
        return token.StartsWith("-", StringComparison.Ordinal)
            ? ("argument", null, null, false, null)
            : ("token", null, null, false, null);
    }

    private static List<string> Split(string? options) =>
        SplitTokens(options).Select(token => token.Value).ToList();

    private static List<ShellToken> SplitTokens(string? options)
    {
        var tokens = new List<ShellToken>();
        if (string.IsNullOrWhiteSpace(options))
            return tokens;

        var current = new StringBuilder();
        var raw = new StringBuilder();
        char? quote = null;
        var escaped = false;
        foreach (var character in options)
        {
            if (escaped)
            {
                current.Append(character);
                raw.Append(character);
                escaped = false;
                continue;
            }
            if (character == '\\' && quote is not '\'')
            {
                raw.Append(character);
                escaped = true;
                continue;
            }
            if (quote is { } active)
            {
                raw.Append(character);
                if (character == active)
                    quote = null;
                else
                    current.Append(character);
                continue;
            }
            if (character is '\'' or '"')
            {
                quote = character;
                raw.Append(character);
                continue;
            }
            if (char.IsWhiteSpace(character))
            {
                if (current.Length > 0)
                {
                    tokens.Add(new ShellToken(current.ToString(), raw.ToString()));
                    current.Clear();
                    raw.Clear();
                }
                continue;
            }
            current.Append(character);
            raw.Append(character);
        }
        if (escaped)
        {
            current.Append('\\');
            raw.Append('\\');
        }
        if (quote is not null)
            throw new InvalidOperationException("The launch-option string has an unterminated quote.");
        if (current.Length > 0)
            tokens.Add(new ShellToken(current.ToString(), raw.ToString()));
        return tokens;
    }

    private sealed record ShellToken(string Value, string Raw);

    private static List<(string Key, string Value)> ParseAssignments(string? value)
    {
        var assignments = new List<(string, string)>();
        if (string.IsNullOrWhiteSpace(value))
            return assignments;
        foreach (var item in value.Split(
            ';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var equals = item.IndexOf('=');
            if (equals <= 0)
                throw new InvalidOperationException(
                    $"'{item}' is not a KEY=VALUE assignment.");
            var key = item[..equals].Trim();
            if (!IsKey(key))
                throw new InvalidOperationException($"'{key}' is not a valid environment key.");
            assignments.Add((key, item[(equals + 1)..].Trim()));
        }
        return assignments;
    }

    private static HashSet<string> ParseKeys(string? value)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(value))
            return keys;
        foreach (var item in value.Split(
            ';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!IsKey(item))
                throw new InvalidOperationException($"'{item}' is not a valid environment key.");
            keys.Add(item);
        }
        return keys;
    }

    private static bool IsKey(string value) =>
        value.Length > 0
        && (char.IsAsciiLetter(value[0]) || value[0] == '_')
        && value.All(character => char.IsAsciiLetterOrDigit(character) || character == '_');

    private static string Quote(string value)
    {
        if (value.Length == 0)
            return "\"\"";
        if (value.All(character => !char.IsWhiteSpace(character)
            && character is not '\'' and not '"' and not '\\'))
        {
            return value;
        }
        var builder = new StringBuilder(value.Length + 2);
        builder.Append('"');
        foreach (var character in value)
        {
            if (character is '"' or '\\')
                builder.Append('\\');
            builder.Append(character);
        }
        builder.Append('"');
        return builder.ToString();
    }
}

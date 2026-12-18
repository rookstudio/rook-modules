using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Re.Abi;
using Re.Application;
using Re.Application.Operations;
using Re.Module.Sdk;
using Re.Product;
using Re.Vocab.Core;

namespace Re.Module.Proton.Compatibility;

internal sealed partial class CompatibilityOperations
{
    private async Task<ProductCommandResult> PrefixInitAsync(
        LibraryPrefixInitInput input,
        CancellationToken ct)
    {
        var id = input.Id.Trim();
        var game = await repository.GetAsync(id, ct).ConfigureAwait(false);
        if (game is null)
            return NotFound(id);
        var profile = game.FindProfile(input.Profile);
        if (profile is null)
            return ProfileNotFound(input.Profile ?? "");
        if (string.IsNullOrWhiteSpace(profile.Prefix))
        {
            return ProductCommandResult.Refusal(
                LocalGameErrors.PrefixMissing,
                "The selected profile has no prefix. Set --prefix before initializing it.");
        }

        if (LibraryRunner.Kind(profile) != LibraryRunnerKinds.Wine)
        {
            return ProductCommandResult.Refusal(
                LocalGameErrors.PrefixUnsupported,
                "Only a wine profile can be initialized with wineboot.");
        }

        var spec = LibraryRunner.BuildPrefixInit(profile);
        var status = LibraryStatusViews.StatusOf(game, profile);
        if (!input.Yes)
        {
            var previewFields = new List<ResultField>
            {
                new("Action", "prefix.init"),
                new("Profile", profile.Id),
                new("Prefix", profile.Prefix),
                new("Command", spec.Display),
                new("Consent", "Re-run with --yes to create and initialize the prefix."),
                new("Next", PrefixInitCommand(id, profile.Id)),
            };
            return new RichProductResult(
                true, previewFields, ProductPanel("Wine prefix preview", previewFields),
                new LocalGameActionResult(
                    false, true, "prefix.init", id, profile.Id, null, spec.Display,
                    null, null, null, PrefixInitCommand(id, profile.Id), status));
        }

        string? processId;
        int exitCode;
        try
        {
            Directory.CreateDirectory(profile.Prefix);
            using var process = Process.Start(LibraryRunner.StartInfo(spec));
            if (process is null)
            {
                return PrefixFailure(
                    id, profile, spec, "The operating system did not start wineboot.");
            }

            processId = process.Id.ToString(CultureInfo.InvariantCulture);
            if (!process.WaitForExit(120_000))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception exception) when (exception is
                    InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    // The timeout diagnostic remains the useful result.
                }

                return PrefixFailure(
                    id, profile, spec, "wineboot did not finish within 120 seconds.");
            }

            exitCode = process.ExitCode;
        }
        catch (Exception exception) when (exception is
            System.ComponentModel.Win32Exception
            or InvalidOperationException
            or IOException
            or UnauthorizedAccessException)
        {
            return PrefixFailure(id, profile, spec, exception.Message);
        }

        if (exitCode != 0)
        {
            return PrefixFailure(
                id, profile, spec, $"wineboot exited with code {exitCode}.");
        }

        var refreshed = await repository.GetAsync(id, ct).ConfigureAwait(false) ?? game;
        var refreshedProfile = refreshed.FindProfile(profile.Id) ?? profile;
        var refreshedStatus = LibraryStatusViews.StatusOf(refreshed, refreshedProfile);
        var fields = new List<ResultField>
        {
            new("Action", "prefix.init"),
            new("Profile", profile.Id),
            new("Prefix", profile.Prefix),
            new("Process id", processId),
            new("Command", spec.Display),
            new("State", "wineboot completed; the prefix exists."),
            new("Next", LibraryStatusViews.StatusCommand(refreshed, refreshedProfile)),
        };
        return new RichProductResult(
            true, fields, ProductPanel("Wine prefix initialized", fields),
            new LocalGameActionResult(
                true, false, "prefix.init", id, profile.Id, processId, spec.Display,
                null, null, null, LibraryStatusViews.StatusCommand(refreshed, refreshedProfile),
                refreshedStatus));
    }

    private static ProductCommandResult PrefixFailure(
        string id,
        LocalLaunchProfile profile,
        LocalLaunchSpec spec,
        string error)
    {
        var fields = new List<ResultField>
        {
            new("Action", "prefix.init"),
            new("Profile", profile.Id),
            new("Prefix", profile.Prefix ?? "none"),
            new("Command", spec.Display),
            new("Error code", LocalGameErrors.PrefixFailed),
            new("Error", error),
        };
        return new RichProductResult(
            false, fields, ProductPanel("Wine prefix refused", fields),
            new LocalGameActionResult(
                false, false, "prefix.init", id, profile.Id, null, spec.Display,
                LocalGameErrors.PrefixFailed, error, null, null, null))
        {
            Error = new ProductError(LocalGameErrors.PrefixFailed, error),
        };
    }

    private static string PrefixInitCommand(string id, string profileId) =>
        $"rl library prefix init {id} --profile {profileId} --yes";

    private async Task<ProductCommandResult> PrefixWinetricksAsync(
        LibraryPrefixWinetricksInput input,
        CancellationToken ct)
    {
        var game = await repository.GetAsync(input.Id.Trim(), ct).ConfigureAwait(false);
        if (game is null)
            return NotFound(input.Id.Trim());
        var profile = game.FindProfile(input.Profile);
        if (profile is null)
            return ProfileNotFound(input.Profile ?? "");
        if (PrefixTools.Validate(profile, requireWine: true) is { } invalid)
            return ProductCommandResult.Refusal(invalid.Code, invalid.Message);

        IReadOnlyList<string> verbs;
        try
        {
            verbs = LibraryText.Split(input.Verbs);
        }
        catch (ArgumentException exception)
        {
            return ProductCommandResult.Refusal(LocalGameErrors.Invalid, exception.Message);
        }

        if (verbs.Count == 0)
        {
            return ProductCommandResult.Refusal(
                LocalGameErrors.Invalid, "At least one winetricks verb is required.");
        }

        var winetricks = PrefixTools.FindWinetricks(options);
        if (winetricks is null)
        {
            return ProductCommandResult.Refusal(
                LocalGameErrors.ToolMissing,
                "winetricks was not found on PATH. Install winetricks or set RL_WINETRICKS.");
        }

        var spec = LibraryRunner.BuildWinetricks(profile, verbs, winetricks);
        var next = PrefixToolCommand(game.Id, profile.Id, "winetricks", input.Verbs);
        if (!input.Yes)
        {
            return PrefixToolPreview(
                game, profile, "winetricks", spec, next,
                "Re-run with --yes to run winetricks.");
        }

        string? processId;
        int exitCode;
        try
        {
            using var process = Process.Start(LibraryRunner.StartInfo(spec));
            if (process is null)
            {
                return PrefixToolFailure(
                    game, profile, "winetricks", spec, null,
                    "The operating system did not start winetricks.");
            }

            processId = process.Id.ToString(CultureInfo.InvariantCulture);
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            exitCode = process.ExitCode;
        }
        catch (Exception exception) when (exception is
            System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return PrefixToolFailure(
                game, profile, "winetricks", spec, null, exception.Message);
        }

        if (exitCode != 0)
        {
            return PrefixToolFailure(
                game, profile, "winetricks", spec, processId,
                $"winetricks exited with code {exitCode}.", exitCode);
        }

        var fields = new List<ResultField>
        {
            new("Action", "prefix.winetricks"),
            new("Game", game.Name),
            new("Profile", profile.Id),
            new("Prefix", profile.Prefix ?? "none"),
            new("Verbs", string.Join(' ', verbs)),
            new("Process id", processId),
            new("Exit code", exitCode.ToString(CultureInfo.InvariantCulture)),
            new("Command", spec.Display),
            new("Next", LibraryStatusViews.StatusCommand(game, profile)),
        };
        return new RichProductResult(
            true, fields, ProductPanel("winetricks finished", fields),
            new PrefixToolResult(
                "prefix.winetricks", game.Id, profile.Id, "winetricks", profile.Prefix,
                spec.Display, false, processId, exitCode, null, null,
                LibraryStatusViews.StatusCommand(game, profile)));
    }

    private async Task<ProductCommandResult> PrefixGuiToolAsync(
        string id,
        string? profileId,
        string tool,
        string? file,
        bool yes,
        CancellationToken ct)
    {
        var game = await repository.GetAsync(id.Trim(), ct).ConfigureAwait(false);
        if (game is null)
            return NotFound(id.Trim());
        var profile = game.FindProfile(profileId);
        if (profile is null)
            return ProfileNotFound(profileId ?? "");
        if (PrefixTools.Validate(profile, requireWine: false) is { } invalid)
            return ProductCommandResult.Refusal(invalid.Code, invalid.Message);

        string? expandedFile = null;
        if (!string.IsNullOrWhiteSpace(file))
        {
            expandedFile = LibraryText.ExpandPath(file);
            if (!File.Exists(expandedFile))
            {
                return ProductCommandResult.Refusal(
                    LocalGameErrors.Invalid, $"Registry file not found: {expandedFile}.");
            }
        }

        var spec = LibraryRunner.BuildTool(profile, tool, expandedFile);
        var next = PrefixToolCommand(game.Id, profile.Id, tool, expandedFile);
        if (!yes)
        {
            return PrefixToolPreview(
                game, profile, tool, spec, next,
                $"Re-run with --yes to start {tool}.");
        }

        string processId;
        try
        {
            using var process = Process.Start(LibraryRunner.StartInfo(spec));
            if (process is null)
            {
                return PrefixToolFailure(
                    game, profile, tool, spec, null,
                    "The operating system did not start the tool.");
            }

            processId = process.Id.ToString(CultureInfo.InvariantCulture);
        }
        catch (Exception exception) when (exception is
            System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return PrefixToolFailure(game, profile, tool, spec, null, exception.Message);
        }

        var fields = new List<ResultField>
        {
            new("Action", "prefix." + tool),
            new("Game", game.Name),
            new("Profile", profile.Id),
            new("Prefix", profile.Prefix ?? "none"),
            new("Process id", processId),
            new("Command", spec.Display),
            new("Process", "started; the configuration window owns its lifetime."),
            new("Next", LibraryStatusViews.StatusCommand(game, profile)),
        };
        return new RichProductResult(
            true, fields, ProductPanel(tool + " started", fields),
            new PrefixToolResult(
                "prefix." + tool, game.Id, profile.Id, tool, profile.Prefix,
                spec.Display, false, processId, null, null, null,
                LibraryStatusViews.StatusCommand(game, profile)));
    }

    private static ProductCommandResult PrefixToolPreview(
        LocalGame game,
        LocalLaunchProfile profile,
        string tool,
        LocalLaunchSpec spec,
        string next,
        string consent)
    {
        var fields = new List<ResultField>
        {
            new("Action", "prefix." + tool),
            new("Game", game.Name),
            new("Profile", profile.Id),
            new("Prefix", profile.Prefix ?? "none"),
            new("Command", spec.Display),
            new("Consent", consent),
            new("Next", next),
        };
        return new RichProductResult(
            true, fields, ProductPanel(tool + " preview", fields),
            new PrefixToolResult(
                "prefix." + tool, game.Id, profile.Id, tool, profile.Prefix,
                spec.Display, true, null, null, null, null, next));
    }

    private static ProductCommandResult PrefixToolFailure(
        LocalGame game,
        LocalLaunchProfile profile,
        string tool,
        LocalLaunchSpec spec,
        string? processId,
        string error,
        int? exitCode = null)
    {
        var fields = new List<ResultField>
        {
            new("Action", "prefix." + tool),
            new("Game", game.Name),
            new("Profile", profile.Id),
            new("Prefix", profile.Prefix ?? "none"),
            new("Command", spec.Display),
            new("Error code", LocalGameErrors.ToolFailed),
            new("Error", error),
        };
        if (exitCode is not null)
            fields.Add(new ResultField(
                "Exit code", exitCode.Value.ToString(CultureInfo.InvariantCulture)));
        return new RichProductResult(
            false, fields, ProductPanel(tool + " failed", fields),
            new PrefixToolResult(
                "prefix." + tool, game.Id, profile.Id, tool, profile.Prefix,
                spec.Display, false, processId, exitCode, LocalGameErrors.ToolFailed,
                error, null))
        {
            Error = new ProductError(LocalGameErrors.ToolFailed, error),
        };
    }

    private static string StopCommand(string id, string sessionId) =>
        $"rl library stop {id} --session {sessionId} --yes";

    private static string PrefixToolCommand(
        string id,
        string profileId,
        string tool,
        string? argument)
    {
        var suffix = string.IsNullOrWhiteSpace(argument)
            ? ""
            : tool == "regedit"
                ? " --file " + LibraryText.Quote(argument)
                : " " + LibraryText.Quote(argument);
        return $"rl library prefix {tool} {id}{suffix} --profile {profileId} --yes";
    }

}

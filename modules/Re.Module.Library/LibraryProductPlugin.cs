using System.Diagnostics;
using System.Globalization;
using Re.Abi;
using Re.Product;
using Re.Vocab.Core;

namespace Re.Module.Library;

/// <summary>Registers the local library and its <c>rl library</c> surface. A local entry is a
/// launch recipe, not an installed ecosystem: Steam, GOG, Wine and emulators stay external.</summary>
internal sealed class LibraryProductPlugin(LibraryOperations operations) : IPlugin
{
    internal static readonly PluginId Id = new("re.product.library");

    public void Configure(IPluginBuilder builder)
    {
        builder.Export<ILibraryOperations>(_ => operations);
        builder.AddLibraryCommands();
    }

    public Task ActivateAsync(IActivationContext context, CancellationToken ct) =>
        Task.CompletedTask;

    public Task DeactivateAsync(CancellationToken ct) => Task.CompletedTask;
}

/// <summary>Turns local recipes, runner readiness and process starts into the shared product
/// result shape. Every write is explicit; nothing here downloads or edits a game.</summary>
internal sealed class LibraryOperations(LibraryRepository repository) : ILibraryOperations
{
    public async Task<ProductCommandResult> ExecuteAsync(
        string operation,
        object input,
        IExecutionContext context,
        CancellationToken ct)
    {
        try
        {
            return (operation, input) switch
            {
                ("library.add", LibraryAddInput value) => await AddAsync(value, ct)
                    .ConfigureAwait(false),
                ("library.list", LibraryListInput) => await ListAsync(ct).ConfigureAwait(false),
                ("library.status", LibraryStatusInput value) => await StatusAsync(value, ct)
                    .ConfigureAwait(false),
                ("library.play", LibraryPlayInput value) => await PlayAsync(value, ct)
                    .ConfigureAwait(false),
                ("library.remove", LibraryRemoveInput value) => await RemoveAsync(value, ct)
                    .ConfigureAwait(false),
                _ => ProductCommandResult.Failure(
                    $"Local library operation '{operation}' is not available in this build."),
            };
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return ProductCommandResult.Failure(exception.Message);
        }
    }

    private async Task<ProductCommandResult> AddAsync(
        LibraryAddInput input,
        CancellationToken ct)
    {
        var id = input.Id.Trim();
        if (!IsValidId(id))
        {
            return ProductCommandResult.Refusal(
                LocalGameErrors.IdInvalid,
                "Use a lowercase id of 1-64 characters: letters, digits, '.', '_' or '-'.");
        }

        if (await repository.GetAsync(id, ct).ConfigureAwait(false) is not null)
        {
            return ProductCommandResult.Refusal(
                LocalGameErrors.Duplicate,
                $"A local game with id '{id}' already exists. Remove it before adding another.");
        }

        var name = input.Name.Trim();
        if (name.Length == 0)
            return ProductCommandResult.Refusal(LocalGameErrors.Invalid, "A display name is required.");

        var executable = LibraryText.NormalizeProgram(input.Executable);
        if (executable.Length == 0)
        {
            return ProductCommandResult.Refusal(
                LocalGameErrors.Invalid, "An executable is required.");
        }

        IReadOnlyDictionary<string, string> environment;
        try
        {
            environment = LibraryText.EnvironmentAssignments(input.Environment);
        }
        catch (ArgumentException exception)
        {
            return ProductCommandResult.Refusal(LocalGameErrors.Invalid, exception.Message);
        }

        var runnerInput = input.Runner?.Trim();
        var runner = string.IsNullOrWhiteSpace(runnerInput)
            || runnerInput.Equals(LibraryRunner.Native, StringComparison.OrdinalIgnoreCase)
            ? LibraryRunner.Native
            : LibraryText.NormalizeProgram(runnerInput);
        var game = new LocalGame(
            id,
            name,
            executable,
            runner,
            string.IsNullOrWhiteSpace(input.RunnerArguments) ? null : input.RunnerArguments.Trim(),
            DirectoryPath(input.WorkingDirectory),
            DirectoryPath(input.Prefix),
            string.IsNullOrWhiteSpace(input.Arguments) ? null : input.Arguments.Trim(),
            environment);
        await repository.SaveAsync(game, ct).ConfigureAwait(false);

        var status = StatusOf(game);
        var fields = StatusFields(status);
        return new FetchProductResult(
            true, fields, StatusView(status), status);
    }

    private async Task<ProductCommandResult> ListAsync(CancellationToken ct)
    {
        var games = await repository.ListAsync(ct).ConfigureAwait(false);
        var views = games.Select(game =>
        {
            var readiness = LibraryRunner.Inspect(game);
            return new LocalGameView(
                game.Id, game.Name, Display(game), game.Executable, readiness.Ready,
                readiness.Summary);
        }).ToArray();
        var fields = views
            .Select(game => new ResultField(
                $"{game.Name} ({game.Id})",
                $"{game.Runner}; {(game.Ready ? "ready" : game.Summary)}"))
            .ToList();
        if (fields.Count == 0)
            fields.Add(new ResultField("Local games", "No local games have been added."));

        var rows = views
            .Select(game => new[]
            {
                ProductPresentation.Cell(game.Id, Emphasis.Muted),
                ProductPresentation.Cell(game.Name),
                ProductPresentation.Cell(game.Runner, Emphasis.Info),
                ProductPresentation.Cell(
                    game.Ready ? "ready" : game.Summary,
                    game.Ready ? Emphasis.Positive : Emphasis.Warning),
            })
            .ToArray();
        return new RichProductResult(
            true,
            fields,
            ProductPresentation.Table("Local games", ["Id", "Game", "Runner", "State"], rows),
            new LocalGameList(views));
    }

    private async Task<ProductCommandResult> StatusAsync(
        LibraryStatusInput input,
        CancellationToken ct)
    {
        var game = await repository.GetAsync(input.Id.Trim(), ct).ConfigureAwait(false);
        if (game is null)
            return NotFound(input.Id);
        var status = StatusOf(game);
        return new FetchProductResult(
            true, StatusFields(status), StatusView(status), status);
    }

    private async Task<ProductCommandResult> PlayAsync(
        LibraryPlayInput input,
        CancellationToken ct)
    {
        var game = await repository.GetAsync(input.Id.Trim(), ct).ConfigureAwait(false);
        if (game is null)
            return NotFound(input.Id);

        var readiness = LibraryRunner.Inspect(game);
        if (!readiness.Ready)
        {
            return ProductCommandResult.Refusal(
                MissingCode(readiness),
                readiness.Summary + " Run 'rl library status " + game.Id + "' for the recipe.");
        }

        IReadOnlyList<string> extra;
        try
        {
            extra = LibraryText.Split(input.Arguments);
        }
        catch (ArgumentException exception)
        {
            return ProductCommandResult.Refusal(LocalGameErrors.Invalid, exception.Message);
        }

        var spec = LibraryRunner.Build(game, extra);
        var status = StatusOf(game);
        if (!input.AllowLaunch)
        {
            var fields = new List<ResultField>
            {
                new("Action", "play"),
                new("Command", spec.Display),
                new("Consent", "Re-run with --allow-launch to start the process."),
                new("Next", $"rl library play {game.Id} --allow-launch"),
            };
            return new RichProductResult(
                true, fields, ProductPanel("Local launch preview", fields),
                new LocalGameActionResult(
                    false, true, "play", game.Id, null, spec.Display, null, null, null,
                    $"rl library play {game.Id} --allow-launch", status));
        }

        string? processId;
        try
        {
            using var process = Process.Start(LibraryRunner.StartInfo(spec));
            if (process is null)
            {
                return LaunchFailure(game.Id, spec, "The operating system did not start the process.");
            }

            processId = process.Id.ToString(CultureInfo.InvariantCulture);
        }
        catch (Exception exception) when (exception is
            System.ComponentModel.Win32Exception
            or InvalidOperationException
            or IOException)
        {
            return LaunchFailure(game.Id, spec, exception.Message);
        }

        var launched = DateTimeOffset.UtcNow;
        var updated = game with
        {
            LastLaunchedAt = launched,
            LaunchCount = game.LaunchCount + 1,
        };
        var warning = await SaveLaunchAsync(updated, ct).ConfigureAwait(false);
        var launchedStatus = StatusOf(updated);
        var resultFields = new List<ResultField>
        {
            new("Action", "play"),
            new("Process id", processId),
            new("Command", spec.Display),
            new("Process", "started; the launcher does not adopt its exit or track playtime."),
            new("Next", $"rl library status {game.Id}"),
        };
        if (warning is not null)
            resultFields.Add(new ResultField("Warning", warning));
        return new RichProductResult(
            true,
            resultFields,
            ProductPanel("Local game started", resultFields),
            new LocalGameActionResult(
                true, false, "play", game.Id, processId, spec.Display, null, null, warning,
                $"rl library status {game.Id}", launchedStatus));
    }

    private async Task<ProductCommandResult> RemoveAsync(
        LibraryRemoveInput input,
        CancellationToken ct)
    {
        var id = input.Id.Trim();
        if (!input.Yes)
        {
            return ProductCommandResult.Refusal(
                LocalGameErrors.RemoveConfirmation,
                $"Re-run with --yes to delete the local recipe '{id}'. Game files are untouched.");
        }

        if (!await repository.DeleteAsync(id, ct).ConfigureAwait(false))
            return NotFound(id);
        var fields = new List<ResultField>
        {
            new("Action", "remove"),
            new("Id", id),
            new("Files", "the game directory and its files were not touched."),
            new("Next", "rl library list"),
        };
        return new RichProductResult(
            true, fields, ProductPanel("Local recipe removed", fields),
            new LocalGameActionResult(
                true, false, "remove", id, null, null, null, null, null, "rl library list", null));
    }

    private static ProductCommandResult LaunchFailure(
        string id,
        LocalLaunchSpec spec,
        string error)
    {
        var fields = new List<ResultField>
        {
            new("Action", "play"),
            new("Command", spec.Display),
            new("Error code", LocalGameErrors.LaunchFailed),
            new("Error", error),
        };
        return new RichProductResult(
            false, fields, ProductPanel("Local launch refused", fields),
            new LocalGameActionResult(
                false, false, "play", id, null, spec.Display, LocalGameErrors.LaunchFailed,
                error, null, $"rl library status {id}", null));
    }

    private static ProductCommandResult NotFound(string id) =>
        ProductCommandResult.Refusal(
            LocalGameErrors.NotFound,
            $"No local game has id '{id}'. Run 'rl library list'.");

    private async Task<string?> SaveLaunchAsync(LocalGame game, CancellationToken ct)
    {
        try
        {
            await repository.SaveAsync(game, ct).ConfigureAwait(false);
            return null;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The game is already running; a bookkeeping failure is a warning, not a refusal.
            return $"Launch state was not saved: {exception.Message}";
        }
    }

    private static LocalGameStatus StatusOf(LocalGame game)
    {
        var readiness = LibraryRunner.Inspect(game);
        var spec = LibraryRunner.Build(game, []);
        var next = readiness.Ready
            ? $"rl library play {game.Id} --allow-launch"
            : null;
        var environmentKeys = new SortedSet<string>(
            game.EnvironmentOrEmpty.Keys, StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(game.Prefix))
            environmentKeys.Add("WINEPREFIX");
        return new LocalGameStatus(
            game.Id,
            game.Name,
            Display(game),
            game.Executable,
            game.WorkingDirectory,
            game.Prefix,
            game.Arguments,
            environmentKeys.ToArray(),
            readiness.ExecutableFound,
            readiness.RunnerFound,
            readiness.WorkingDirectoryFound,
            readiness.PrefixFound,
            readiness.Ready,
            readiness.Summary,
            next,
            spec.Display,
            game.LastLaunchedAt,
            game.LaunchCount);
    }

    private static List<ResultField> StatusFields(LocalGameStatus status)
    {
        var fields = new List<ResultField>
        {
            new("Name", status.Name),
            new("Id", status.Id),
            new("Runner", status.Runner),
            new("Executable", HomePath(status.Executable)),
            new("Working dir", HomePath(status.WorkingDirectory) ?? "executable folder"),
            new("Prefix", status.Prefix is null
                ? "none"
                : $"{HomePath(status.Prefix)} ({(status.PrefixFound ? "exists" : "not created")})"),
            new("Arguments", status.Arguments ?? "none"),
            new("Environment", status.EnvironmentKeys.Count == 0
                ? "none"
                : string.Join(", ", status.EnvironmentKeys)),
            new("Ready", status.Ready ? "yes" : "no"),
            new("State", status.Summary),
            new("Command", status.Command),
            new("Launched", status.LastLaunchedAt is { } launched
                ? $"{launched.ToString("u", CultureInfo.InvariantCulture)} "
                    + $"({status.LaunchCount} times)"
                : "never"),
        };
        if (status.Next is { Length: > 0 } next)
            fields.Add(new ResultField("Next", next));
        return fields;
    }

    private static FetchView StatusView(LocalGameStatus status)
    {
        var sections = new List<FetchSection>
        {
            new(
                "Game",
                [
                    ProductPresentation.Fact(FetchIcon.Package, "Name", status.Name),
                    ProductPresentation.Fact(FetchIcon.Info, "Id", status.Id, Emphasis.Muted),
                    ProductPresentation.Fact(FetchIcon.Target, "Runner", status.Runner,
                        Emphasis.Info),
                ]),
            new(
                "Files",
                [
                    ProductPresentation.Fact(
                        FetchIcon.Path, "Executable", HomePath(status.Executable),
                        status.ExecutableFound ? Emphasis.Neutral : Emphasis.Negative),
                    ProductPresentation.Fact(
                        FetchIcon.Data, "Work dir",
                        HomePath(status.WorkingDirectory) ?? "executable folder",
                        status.WorkingDirectoryFound ? Emphasis.Neutral : Emphasis.Negative),
                    ProductPresentation.Fact(
                        FetchIcon.Data, "Prefix",
                        status.Prefix is null
                            ? "none"
                            : HomePath(status.Prefix),
                        status.Prefix is null || status.PrefixFound
                            ? Emphasis.Muted
                            : Emphasis.Warning),
                    ProductPresentation.Fact(
                        FetchIcon.State, "Ready", status.Ready ? "yes" : "no",
                        status.Ready ? Emphasis.Positive : Emphasis.Warning),
                ]),
            new(
                "Launch",
                [
                    ProductPresentation.Fact(FetchIcon.Play, "Command", status.Command),
                    ProductPresentation.Fact(
                        FetchIcon.Key, "Environment",
                        status.EnvironmentKeys.Count == 0
                            ? "none"
                            : string.Join(", ", status.EnvironmentKeys)),
                    ProductPresentation.Fact(
                        FetchIcon.Clock, "Last launch",
                        status.LastLaunchedAt is { } launched
                            ? launched.ToString("u", CultureInfo.InvariantCulture)
                            : "never"),
                ]),
        };
        return ProductPresentation.Fetch(
            $"{status.Name} @ local",
            new FetchEmblem(status.Name, "library:" + status.Id),
            sections,
            status.Next);
    }

    private static PresentationView ProductPanel(string title, IReadOnlyList<ResultField> fields) =>
        ProductPresentation.Panel(title, fields);

    private static string Display(LocalGame game) =>
        string.IsNullOrWhiteSpace(game.Runner)
            || game.Runner.Equals(LibraryRunner.Native, StringComparison.OrdinalIgnoreCase)
            ? "native"
            : game.Runner;

    private static string MissingCode(LocalReadiness readiness) =>
        !readiness.ExecutableFound
            ? LocalGameErrors.ExecutableMissing
            : !readiness.RunnerFound
                ? LocalGameErrors.RunnerMissing
                : LocalGameErrors.WorkingDirectoryMissing;

    private static bool IsValidId(string value)
    {
        if (value.Length is 0 or > 64 || !char.IsAsciiLetterOrDigit(value[0]))
            return false;
        return value.All(character =>
            char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-');
    }

    private static string? DirectoryPath(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? null
            : Path.GetFullPath(LibraryText.ExpandPath(value));

    private static string? HomePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return path;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(home))
            return path;
        home = Path.TrimEndingDirectorySeparator(home);
        if (path.Equals(home, StringComparison.Ordinal))
            return "~";
        var prefix = home + Path.DirectorySeparatorChar;
        return path.StartsWith(prefix, StringComparison.Ordinal)
            ? "~" + path[home.Length..]
            : path;
    }
}

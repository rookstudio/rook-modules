using Re.Abi;
using Re.Kernel.Contracts;
using Re.Vocab.Core;

namespace Re.Module.Library.Local;

/// <summary>The launchable contribution for one local recipe. A recipe is a platform subject like
/// any game instance: the shared <c>ILaunchWorkflow</c> owns consent, the kernel journal, process
/// supervision and play-time, while this class only describes the exact argv and starts the
/// approved request verbatim.</summary>
internal sealed class LocalRecipeLaunch(LibraryRecipeStore repository) : ILaunchable
{
    internal const string Kind = "library:recipe";

    private readonly object _gate = new();
    private IReadOnlyList<string> _arguments = [];

    /// <summary>Sets extra game arguments for the next launch. The product command supplies
    /// <c>--args</c> here; the platform launch request itself carries no free-form argument
    /// list.</summary>
    public void SetArguments(IReadOnlyList<string>? arguments)
    {
        lock (_gate)
            _arguments = arguments?.ToArray() ?? [];
    }

    /// <inheritdoc />
    public async Task<LaunchDescription> DescribeAsync(
        EntityRef subject,
        LaunchRequest request,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (game, profile) = await ResolveAsync(subject, ct).ConfigureAwait(false);
        var readiness = LibraryRunner.Inspect(profile);
        if (!readiness.Ready)
        {
            throw new InvalidOperationException(
                readiness.Summary + " Run 'rl library status " + game.Id + "' for the recipe.");
        }

        IReadOnlyList<string> extra;
        lock (_gate)
            extra = _arguments;
        var spec = LibraryRunner.Build(profile, extra);
        return new LaunchDescription(
            spec.Program,
            spec.Arguments,
            spec.WorkingDirectory ?? Directory.GetCurrentDirectory(),
            new Dictionary<string, string>(StringComparer.Ordinal),
            new Dictionary<string, SecretRef>(StringComparer.Ordinal),
            ProcessOwnership.Platform,
            Caveat: "The launcher starts this recipe; game files and the prefix stay outside "
                + "its custody.",
            Play: new PlayDescriptor(
                LibraryGameStatus.IdPrefix + game.Id,
                game.Name,
                profile.Id,
                profile.Name,
                request.Identity?.Id,
                Tracking: PlayTracking.Supervised))
        {
            Environment = spec.Environment,
        };
    }

    /// <inheritdoc />
    public Task<ProcessOutcome> StartAsync(
        EntityRef subject,
        LaunchRequest request,
        LaunchDescription approved,
        IProcessStarter starter,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(approved);
        ArgumentNullException.ThrowIfNull(starter);
        // Start exactly what was previewed and approved. Rebuilding the recipe here would let a
        // changed file diverge from the consent the person gave.
        var spec = new ProcessSpec(
            approved.Executable,
            approved.Arguments,
            approved.WorkingArea,
            approved.Areas,
            approved.Environment,
            approved.Secrets,
            WaitForExit: true,
            new Dictionary<string, string>(StringComparer.Ordinal),
            ProcessOwnership.Platform);
        return starter.StartAsync(spec, ct);
    }

    internal static (string GameId, string? ProfileId) ParseSubject(string subject)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subject);
        var value = subject.StartsWith(LibraryGameStatus.IdPrefix, StringComparison.Ordinal)
            ? subject[LibraryGameStatus.IdPrefix.Length..]
            : subject;
        var separator = value.LastIndexOf('@');
        return separator < 0
            ? (value, null)
            : (value[..separator], value[(separator + 1)..]);
    }

    private async Task<(LocalGame Game, LocalLaunchProfile Profile)> ResolveAsync(
        EntityRef subject,
        CancellationToken ct)
    {
        if (!subject.Kind.Equals(Kind, StringComparison.Ordinal))
            throw new ArgumentException("The subject is not a local recipe.", nameof(subject));
        var (gameId, profileId) = ParseSubject(subject.Id);
        var game = await repository.GetAsync(gameId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"No local recipe '{gameId}' exists.");
        var profile = game.FindProfile(profileId)
            ?? throw new InvalidOperationException(
                profileId is null
                    ? $"The local recipe '{gameId}' has no launch profile."
                    : $"The local recipe '{gameId}' has no profile '{profileId}'.");
        return (game, profile);
    }
}

/// <summary>The filesystem authority one local recipe asks the kernel to grant. The recipe owns
/// no game bytes: every root is borrowed from the person's install, so a launch may start there
/// without claiming custody the library does not have.</summary>
internal sealed class LocalRecipeStorage(LibraryRecipeStore repository) : IStorageBoundaryProvider
{
    /// <inheritdoc />
    public async Task<StorageBoundaryDeclaration> DescribeAsync(
        EntityRef subject,
        CancellationToken ct)
    {
        var (gameId, profileId) = LocalRecipeLaunch.ParseSubject(subject.Id);
        var game = await repository.GetAsync(gameId, ct).ConfigureAwait(false);
        var profile = game?.FindProfile(profileId);
        if (game is null || profile is null)
            return new StorageBoundaryDeclaration([], []);

        var roots = new List<WritableRootDeclaration>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Add(string? path)
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path))
                return;
            if (seen.Add(path))
                roots.Add(new WritableRootDeclaration("fs", path, Custody.Borrowed));
        }

        Add(profile.Prefix);
        var spec = LibraryRunner.Build(profile, []);
        Add(spec.WorkingDirectory);
        Add(Path.GetDirectoryName(profile.Executable));
        Add(Path.GetDirectoryName(spec.Program));
        return new StorageBoundaryDeclaration(roots, []);
    }
}

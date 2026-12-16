using Re.Product;

namespace Re.Module.Library;

/// <summary>Maps the active library projection into the host-owned read-model row shape and
/// publishes it as a best-effort side effect of a successful live build. A publication fault is
/// ignored here and can never break a library command.</summary>
internal static class LibraryReadModelProjection
{
    internal static void Publish(
        LibraryReadModelPublisher? publisher,
        IReadOnlyList<LibraryEntryView> entries,
        IReadOnlyDictionary<string, string> aliases)
    {
        if (publisher is null)
            return;
        try
        {
            var rows = new LibraryReadModelEntryView[entries.Count];
            for (var index = 0; index < entries.Count; index++)
                rows[index] = ToRow(entries[index]);
            publisher.Publish(
                rows,
                aliases.Count == 0 ? null : aliases);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException
            and not OperationCanceledException)
        {
            // The read model is an optimization for passive surfaces; live output stays truth.
        }
    }

    private static LibraryReadModelEntryView ToRow(LibraryEntryView entry)
    {
        var targets = new LibraryReadModelTargetView[entry.Targets.Count];
        for (var index = 0; index < entry.Targets.Count; index++)
        {
            var target = entry.Targets[index];
            targets[index] = new LibraryReadModelTargetView(
                target.Id,
                target.Name,
                target.Kind,
                target.Isolation,
                target.Version,
                target.ContentCount,
                target.Active,
                target.Installed,
                target.Detail,
                target.Capabilities,
                target.Facts)
            {
                Activity = target.Activity,
            };
        }

        var steps = new LibraryReadModelStepView[entry.Steps.Count];
        for (var index = 0; index < entry.Steps.Count; index++)
        {
            var step = entry.Steps[index];
            steps[index] = new LibraryReadModelStepView(step.Label, step.Done, step.Command);
        }

        return new LibraryReadModelEntryView(
            entry.Id,
            entry.GameId,
            entry.Name,
            entry.SortName,
            entry.Year,
            entry.Developer,
            entry.Platform,
            entry.Genres,
            entry.Categories,
            entry.Tags,
            entry.Runner,
            entry.RunnerKind,
            entry.ProfileCount,
            entry.LaunchCount,
            entry.Favorite,
            entry.Hidden,
            entry.Ready,
            entry.Summary,
            entry.LastLaunchedAt,
            entry.PlaytimeSeconds,
            entry.ArtworkPath,
            entry.Source,
            entry.Kind,
            entry.InstallState,
            entry.InstallDetail,
            targets,
            entry.SelectedTargetId,
            steps,
            entry.Next,
            entry.Instances,
            entry.SelectedInstanceId,
            entry.Capabilities,
            entry.Facts,
            entry.AddedAt,
            entry.Notes,
            entry.Stale)
        {
            OwningStore = entry.OwningStore,
            ExternalIdentity = entry.ExternalIdentity,
        };
    }
}

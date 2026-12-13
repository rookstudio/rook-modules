using System.Globalization;
using Re.GameKit;
using Re.Module.Sdk;
using Re.Product;
using Re.Vocab.Core;

namespace Re.Module.Library;

/// <summary>Renders the unified library projection. The core owns no recipe fields: it draws the
/// platform contribution, the user overlay and the source badge, and links to the owning module
/// for depth.</summary>
internal static class LibraryPresentation
{
    internal static PresentationView EntryListView(IReadOnlyList<LibraryEntryView> entries,
        int matches, int available)
    {
        if (entries.Count == 0)
            return PresentationView.Detail("Library", [
                PresentedField.Of("", available == 0 ? "No games in the library yet." : "No games match these filters."),
                PresentedField.Of("Next", available == 0 ? "rl library --help" : "rl library list --include-hidden"),
            ]);

        var rows = entries.Select(entry =>
        {
            var year = entry.Year is { } value ? $" ({value})" : "";
            var flags = EntryFlags(entry);
            var name = (flags.Length == 0 ? "" : flags + " ") + entry.Name + year;
            var source = string.IsNullOrEmpty(entry.RunnerKind) || entry.RunnerKind == entry.Source
                ? entry.Source : $"{entry.Source} · {entry.RunnerKind}";
            return (IReadOnlyList<PresentedValue>)[
                new(name, entry.Favorite ? Emphasis.Accent : Emphasis.Neutral),
                new(entry.Id, Emphasis.Info),
                new(source, Emphasis.Muted),
                new(Playtime(entry.PlaytimeSeconds)),
                new(entry.Stale ? "stale" : entry.Ready ? "ready" : "setup",
                    entry.Ready && !entry.Stale ? Emphasis.Positive : Emphasis.Warning),
            ];
        }).ToArray();
        var count = entries.Count == matches ? $"{matches}" : $"{entries.Count} of {matches}";
        var ready = entries.Count(entry => entry.Ready && !entry.Stale);
        var sections = new List<PresentationSection>
        {
            new TableSection(["Game", "ID", "Source", "Playtime", "State"], rows)
            {
                Title = $"Library ({count}) · {ready} ready",
            },
        };
        var actions = entries.Where(entry => !entry.Ready || entry.Stale).Select(entry =>
        {
            var fields = new List<PresentedField>();
            if (!string.IsNullOrWhiteSpace(entry.Summary))
                fields.Add(PresentedField.Of("", entry.Summary));
            var next = entry.Stale ? "rl library list --refresh" : entry.Next;
            if (!string.IsNullOrWhiteSpace(next) && next != entry.Summary)
                fields.Add(PresentedField.Of("Next", next));
            return new PresentedCard(entry.Name, null, fields) { TitleEmphasis = Emphasis.Warning };
        }).Where(card => card.Fields.Count > 0).ToArray();
        if (actions.Length > 0)
            sections.Add(new CardsSection(actions) { Title = "Needs attention" });
        return new PresentationView(sections);
    }

    internal static IReadOnlyList<ResultField> EntryListFields(
        IReadOnlyList<LibraryEntryView> entries,
        int total)
    {
        var ready = entries.Count(entry => entry.Ready);
        var fields = new List<ResultField>
        {
            new("Games", entries.Count.ToString(CultureInfo.InvariantCulture)),
            new("Total", total.ToString(CultureInfo.InvariantCulture)),
            new("Ready", ready.ToString(CultureInfo.InvariantCulture)),
        };
        if (entries.Count == 0)
            fields.Add(new ResultField("Library", "No library entries match this list."));
        return fields;
    }

    internal static FetchView EntryView(LibraryEntryView entry)
    {
        var sections = new List<FetchSection>
        {
            new(
                "Entry",
                [
                    ProductPresentation.Fact(FetchIcon.Info, "Source", entry.Source),
                    ProductPresentation.Fact(
                        FetchIcon.State, "Install",
                        entry.InstallDetail ?? entry.InstallState,
                        entry.Ready ? Emphasis.Positive : Emphasis.Warning),
                    ProductPresentation.Fact(
                        FetchIcon.Info, "Targets",
                        entry.Targets.Count.ToString(CultureInfo.InvariantCulture)),
                    ProductPresentation.Fact(
                        FetchIcon.Info, "Capabilities",
                        Join(entry.Capabilities)),
                ]),
        };
        if (entry.Targets.Count > 0)
        {
            sections.Add(new FetchSection(
                "Targets",
                entry.Targets.Select(target => ProductPresentation.Fact(
                    target.Active ? FetchIcon.State : FetchIcon.Info,
                    target.Name,
                    target.Detail ?? target.Kind,
                    target.Active ? Emphasis.Positive : Emphasis.Muted)).ToArray()));
        }

        if (entry.Steps.Count > 0)
        {
            sections.Add(new FetchSection(
                "Readiness",
                entry.Steps.Select(step => ProductPresentation.Fact(
                    step.Done ? FetchIcon.State : FetchIcon.Info,
                    step.Label,
                    step.Done ? "done" : step.Command ?? "pending",
                    step.Done ? Emphasis.Positive : Emphasis.Warning)).ToArray()));
        }

        if (entry.Notes is { Length: > 0 } notes)
        {
            sections.Add(new FetchSection(
                "Notes",
                [ProductPresentation.Fact(FetchIcon.Info, "Notes", notes, Emphasis.Muted)]));
        }

        return ProductPresentation.Fetch(
            $"{entry.Name} @ {entry.Source}",
            new FetchEmblem(entry.Name, entry.GameId),
            sections,
            entry.Next,
            ImageArt.FromFile(entry.ArtworkPath));
    }

    internal static IReadOnlyList<ResultField> EntryFields(LibraryEntryView entry)
    {
        var fields = new List<ResultField>
        {
            new("Id", entry.Id),
            new("Game id", entry.GameId),
            new("Name", entry.Name),
            new("Source", entry.Source),
            new("Kind", entry.Kind),
            new("Ready", entry.Ready ? "yes" : "no"),
            new("Summary", entry.Summary),
            new("Install", entry.InstallDetail ?? entry.InstallState),
            new("Targets", entry.Targets.Count.ToString(CultureInfo.InvariantCulture)),
            new("Favorite", entry.Favorite ? "yes" : "no"),
            new("Hidden", entry.Hidden ? "yes" : "no"),
        };
        if (entry.Next is { Length: > 0 } next)
            fields.Add(new ResultField("Next", next));
        return fields;
    }

    internal static PresentationView ProductPanel(
        string title,
        IReadOnlyList<ResultField> fields) =>
        ProductPresentation.Panel(title, fields);

    internal static string Playtime(long seconds) => DisplayText.PlaytimeOrNever(seconds);

    internal static string Join(IReadOnlyList<string> values) =>
        values.Count == 0 ? "none" : string.Join(", ", values);

    private static string EntryFlags(LibraryEntryView entry)
    {
        if (!entry.Favorite && !entry.Hidden)
            return string.Empty;
        return string.Join(" ", new[]
        {
            entry.Favorite ? "★" : null,
            entry.Hidden ? "hidden" : null,
        }.Where(value => value is not null));
    }
}

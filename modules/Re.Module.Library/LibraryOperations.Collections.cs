using Re.Product;
using Re.Vocab.Core;

namespace Re.Module.Library;

internal sealed partial class LibraryOperations
{
    private async Task<ProductCommandResult> CollectionListAsync(CancellationToken ct)
    {
        var list = await collections.ListAsync(ct).ConfigureAwait(false);
        return CollectionResult(list, "Collections");
    }

    private async Task<ProductCommandResult> CollectionAddAsync(
        LibraryCollectionAddInput input,
        CancellationToken ct)
    {
        var list = await collections.CreateAsync(input.Name, ct).ConfigureAwait(false);
        return CollectionResult(list, "Collection");
    }

    private async Task<ProductCommandResult> CollectionRenameAsync(
        LibraryCollectionRenameInput input,
        CancellationToken ct)
    {
        var list = await collections.RenameAsync(input.Name, input.NewName, ct).ConfigureAwait(false);
        return CollectionResult(list, "Collection");
    }

    private async Task<ProductCommandResult> CollectionRemoveAsync(
        LibraryCollectionRemoveInput input,
        CancellationToken ct)
    {
        if (!input.Yes)
        {
            return ProductCommandResult.Refusal(
                LibraryCollectionErrors.Confirmation,
                $"Pass --yes to delete collection '{input.Name}'.");
        }

        var list = await collections.DeleteAsync(input.Name, ct).ConfigureAwait(false);
        return CollectionResult(list, "Collection");
    }

    private async Task<ProductCommandResult> CollectionMemberAsync(
        LibraryCollectionMemberInput input,
        CancellationToken ct)
    {
        var list = await collections.SetMemberAsync(
            input.Name, input.Id, !input.Remove, ct).ConfigureAwait(false);
        return CollectionResult(list, "Collection");
    }

    private static ProductCommandResult CollectionResult(
        IReadOnlyList<LibraryCollectionRecord> records,
        string title)
    {
        var views = records
            .Select(collection => new LibraryCollectionView(collection.Name, collection.Members))
            .ToArray();
        var fields = new List<ResultField>
        {
            new("Collections", views.Length.ToString(
                System.Globalization.CultureInfo.InvariantCulture)),
        };
        foreach (var view in views)
        {
            fields.Add(new ResultField(
                view.Name,
                view.Members.Count == 0 ? "(empty)" : string.Join(", ", view.Members)));
        }

        var payload = new LibraryCollectionList(views, views.Length);
        if (views.Length == 0)
            return new ProductCommandResult(true, fields, payload);

        var rows = views
            .Select(view => (IReadOnlyList<PresentedValue>)
            [
                new(view.Name, Emphasis.Accent),
                new(view.Members.Count.ToString(
                    System.Globalization.CultureInfo.InvariantCulture), Emphasis.Info),
                new(view.Members.Count == 0 ? "empty" : string.Join(", ", view.Members),
                    Emphasis.Muted),
            ])
            .ToArray();
        var v = new PresentationView(
        [
            new TableSection(["Collection", "Titles", "Members"], rows)
            {
                Title = $"{title} ({views.Length})",
            },
        ]);
        return new RichProductResult(true, fields, v, payload);
    }
}

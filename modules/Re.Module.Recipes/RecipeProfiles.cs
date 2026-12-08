using Re.GameFamilies.BepInEx;

namespace Re.Module.Recipes;

/// <summary>The profile operations the command surface needs, independent of loader family.</summary>
internal interface IRecipeProfiles
{
    string? ActiveName { get; }
    IReadOnlyList<BepInExProfileSummary> List();
    BepInExProfileDocument Read(string name);
    BepInExProfileSummary Create(string name);
    BepInExProfileResult Activate(string name, bool adopt);
    void Delete(string name);
    string EnsureDefaultActive();
    BepInExProfileResult EnsureActiveLinks();
    Task ApplyAsync(BepInExProfileChange change, CancellationToken ct);
    BepInExRemoveResult Remove(IReadOnlyList<string> tokens, bool force);
}

/// <summary>Adapts the BepInEx profile store to the family-neutral command interface.</summary>
internal sealed class BepInExRecipeProfiles(BepInExContentProfiles inner) : IRecipeProfiles
{
    public string? ActiveName => inner.ActiveName;

    public IReadOnlyList<BepInExProfileSummary> List() => inner.List();

    public BepInExProfileDocument Read(string name) => inner.Read(name);

    public BepInExProfileSummary Create(string name) => inner.Create(name);

    public BepInExProfileResult Activate(string name, bool adopt) => inner.Activate(name, adopt);

    public void Delete(string name) => inner.Delete(name);

    public string EnsureDefaultActive() => inner.EnsureDefaultActive();

    public BepInExProfileResult EnsureActiveLinks() => inner.EnsureActiveLinks();

    public Task ApplyAsync(BepInExProfileChange change, CancellationToken ct) =>
        inner.ApplyAsync(change, ct);

    public BepInExRemoveResult Remove(IReadOnlyList<string> tokens, bool force) =>
        inner.Remove(tokens, force);
}

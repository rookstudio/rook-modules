using Re.GameKit;

namespace Re.Steam;

/// <summary>Small mutable-tree helpers over Valve KeyValues documents. Parsed Steam documents are
/// mutable dictionaries; a missing or scalar section is replaced with an object so an edit can
/// target the exact key without a second parser.</summary>
internal static class ValveKeyValuesTree
{
    internal static Dictionary<string, object> Mutable(
        IReadOnlyDictionary<string, object> value)
    {
        if (value is Dictionary<string, object> dictionary)
            return dictionary;
        return new Dictionary<string, object>(value, StringComparer.OrdinalIgnoreCase);
    }

    internal static Dictionary<string, object> Ensure(
        Dictionary<string, object> parent,
        string key)
    {
        if (parent.TryGetValue(key, out var value)
            && value is IReadOnlyDictionary<string, object> existing)
        {
            var mutable = Mutable(existing);
            parent[key] = mutable;
            return mutable;
        }

        var created = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        parent[key] = created;
        return created;
    }
}

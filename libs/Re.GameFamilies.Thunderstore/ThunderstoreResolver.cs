namespace Re.GameFamilies.Thunderstore;

/// <summary>The exact dependency closure of a set of requested packages. Loader packages are kept
/// apart from mod dependencies so a caller can install the loader through its own primitive.</summary>
public sealed record ThunderstoreResolution(
    IReadOnlyList<ThunderstorePackageRef> Requested,
    IReadOnlyList<ThunderstorePackageRef> Dependencies,
    IReadOnlyList<ThunderstorePackageVersion> Versions,
    IReadOnlyList<ThunderstorePackageSpec> LoaderRequirements,
    IReadOnlyList<string> Warnings);

/// <summary>Resolves requested package spellings into one exact, cycle-safe dependency closure.
/// Search is used only for bare display names. Nothing is downloaded or installed.</summary>
public sealed class ThunderstoreResolver
{
    /// <summary>The maximum number of package nodes one resolution may visit.</summary>
    public const int MaxNodes = 500;

    private readonly IThunderstoreClient _client;
    private readonly string _loaderNamespace;
    private readonly string _loaderName;

    /// <summary>Creates a resolver that treats one package identity as the loader.</summary>
    public ThunderstoreResolver(
        IThunderstoreClient client,
        string loaderNamespace,
        string loaderName)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        if (string.IsNullOrWhiteSpace(loaderNamespace))
        {
            throw new ArgumentException("A loader namespace is required.", nameof(loaderNamespace));
        }
        if (string.IsNullOrWhiteSpace(loaderName))
        {
            throw new ArgumentException("A loader name is required.", nameof(loaderName));
        }
        _loaderNamespace = loaderNamespace.Trim();
        _loaderName = loaderName.Trim();
    }

    /// <summary>Resolves every token and its exact dependency closure.</summary>
    public async Task<ThunderstoreResolution> ResolveAsync(
        IReadOnlyList<string> tokens,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        var requested = new List<ThunderstorePackageRef>();
        var dependencies = new List<ThunderstorePackageRef>();
        var versions = new Dictionary<string, ThunderstorePackageVersion>(
            StringComparer.OrdinalIgnoreCase);
        var loaderRequirements = new List<ThunderstorePackageSpec>();
        var warnings = new List<string>();
        var pending = new Queue<(ThunderstorePackageSpec Spec, bool Root)>();

        foreach (var token in tokens)
        {
            if (string.IsNullOrWhiteSpace(token))
            {
                warnings.Add("Ignored an empty package name.");
                continue;
            }
            var spec = ThunderstorePackageSpec.TryParse(token, out var parsed)
                ? parsed
                : await ResolveDisplayNameAsync(token, ct).ConfigureAwait(false);
            pending.Enqueue((spec, true));
        }

        var guard = 0;
        while (pending.Count > 0)
        {
            if (++guard > MaxNodes)
            {
                throw new ThunderstoreException(
                    $"The dependency graph is larger than {MaxNodes} packages.");
            }
            var (spec, root) = pending.Dequeue();
            if (IsLoader(spec.Namespace, spec.Name))
            {
                if (!versions.ContainsKey(spec.Key))
                {
                    var version = await ResolveVersionAsync(spec, ct).ConfigureAwait(false);
                    versions[version.Key] = version;
                    requested.Add(ToRef(version));
                }
                continue;
            }
            if (versions.TryGetValue(spec.Key, out var known)
                && spec.Version is { } wanted
                && !string.Equals(known.Version, wanted, StringComparison.Ordinal))
            {
                warnings.Add(
                    $"{spec.Key} is pinned at both {known.Version} and {wanted}; keeping "
                    + $"{known.Version}. Remove one of the packages or choose a compatible version.");
            }
            if (!versions.TryGetValue(spec.Key, out var resolvedVersion))
            {
                resolvedVersion = await ResolveVersionAsync(spec, ct).ConfigureAwait(false);
                versions[resolvedVersion.Key] = resolvedVersion;
                var reference = ToRef(resolvedVersion);
                if (root)
                    requested.Add(reference);
                else
                    dependencies.Add(reference);
            }
            else if (root && requested.All(candidate => !string.Equals(
                         candidate.Key, spec.Key, StringComparison.OrdinalIgnoreCase)))
            {
                requested.Add(ToRef(resolvedVersion));
            }

            foreach (var dependencyText in resolvedVersion.Dependencies)
            {
                if (!ThunderstorePackageSpec.TryParse(dependencyText, out var dependency))
                {
                    warnings.Add(
                        $"{resolvedVersion.Key} has a dependency this launcher cannot parse: "
                        + dependencyText);
                    continue;
                }
                if (IsLoader(dependency.Namespace, dependency.Name))
                {
                    loaderRequirements.Add(dependency);
                    continue;
                }
                if (versions.ContainsKey(dependency.Key))
                    continue;
                if (dependency.Version is null)
                {
                    warnings.Add(
                        $"{resolvedVersion.Key} names dependency {dependencyText} without a "
                        + "version.");
                    continue;
                }
                pending.Enqueue((dependency, false));
            }
        }

        return new ThunderstoreResolution(
            requested.ToArray(),
            dependencies.ToArray(),
            versions.Values.ToArray(),
            loaderRequirements.ToArray(),
            warnings.ToArray());
    }

    private static ThunderstorePackageRef ToRef(ThunderstorePackageVersion version) =>
        new(version.Namespace, version.Name, version.Version);

    private bool IsLoader(string @namespace, string name) =>
        @namespace.Equals(_loaderNamespace, StringComparison.OrdinalIgnoreCase)
        && name.Equals(_loaderName, StringComparison.OrdinalIgnoreCase);

    private async Task<ThunderstorePackageSpec> ResolveDisplayNameAsync(
        string token,
        CancellationToken ct)
    {
        var page = await _client.SearchAsync(token, 10, ct).ConfigureAwait(false);
        var exact = page.Packages
            .Where(package => string.Equals(
                package.Name, token, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (exact.Length == 1)
        {
            return new ThunderstorePackageSpec(exact[0].Namespace, exact[0].Name, null, token);
        }
        if (exact.Length > 1 || page.Packages.Count > 1)
        {
            var candidates = (exact.Length > 1 ? exact : page.Packages.ToArray())
                .Select(package => package.FullName)
                .ToArray();
            throw new ThunderstoreException(
                $"'{token}' is ambiguous on Thunderstore. Use one of: "
                + string.Join(", ", candidates));
        }
        if (page.Packages.Count == 1)
        {
            return new ThunderstorePackageSpec(
                page.Packages[0].Namespace, page.Packages[0].Name, null, token);
        }
        throw new ThunderstoreNotFoundException(
            $"Thunderstore has no package matching '{token}'.");
    }

    private async Task<ThunderstorePackageVersion> ResolveVersionAsync(
        ThunderstorePackageSpec spec,
        CancellationToken ct) =>
        spec.Version is { } version
            ? await _client.GetVersionAsync(spec.Namespace, spec.Name, version, ct)
                .ConfigureAwait(false)
            : await _client.GetLatestAsync(spec.Namespace, spec.Name, ct)
                .ConfigureAwait(false);
}

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Re.GameFamilies.Content;
using Re.GameFamilies.Loaders;
using Re.GameKit;
using Re.Product;
using Re.Product.Sharing;

namespace Re.Module.Recipes;

/// <summary>A pack's contribution to shared profiles. A target is one named profile; a capture
/// writes the exact package identities, their enabled state and, only on request, the profile's
/// config files as bounded attachments. An import re-creates the package set through the exact
/// package primitive, writes the selected config attachments under the family's config roots and
/// activates the profile. Identity and transport belong to the sharing core; this adapter only
/// names what belongs to the pack.</summary>
internal sealed class RecipeShareGame :
    IShareGame, IShareGamePayloadContract, IShareGameLocalAdditions
{
    private readonly RecipeRuntime runtime;
    private readonly RecipePackageService? packages;
    private readonly string _gameId;
    private readonly string _packId;
    private readonly string _displayName;
    private readonly PackRegistration? _registration;
    private GamePack? _pack;

    public RecipeShareGame(
        RecipeRuntime runtime,
        GamePack pack,
        RecipePackageService? packages = null)
    {
        this.runtime = runtime;
        this.packages = packages;
        _pack = pack;
        _gameId = pack.EcosystemId;
        _packId = pack.Id;
        _displayName = pack.DisplayName;
        _registration = PackRegistration.From(pack);
    }

    public RecipeShareGame(
        RecipeRuntime runtime,
        PackRegistration registration,
        RecipePackageService? packages = null)
    {
        this.runtime = runtime;
        this.packages = packages;
        _gameId = registration.EcosystemId;
        _packId = registration.Id;
        _displayName = registration.DisplayName;
        _registration = registration;
    }

    // Full pack bodies are materialized only when a target/capture/apply method needs them.
    private GamePack pack => _pack ??= runtime.RequirePack(_packId);

    /// <summary>The payload schema this adapter writes and the only one it accepts.</summary>
    public const string PayloadKind = "recipes/profile-v1";

    /// <inheritdoc />
    public SharePayloadContract PayloadContract =>
        SharePayloadContract.GameOwned("recipe share payload is a game-owned pack recipe");

    /// <inheritdoc />
    public bool SupportsLocalAdditions => true;

    /// <summary>The one payload schema revision.</summary>
    public const int PayloadSchema = 1;

    /// <summary>One config file may travel at most 1 MiB.</summary>
    public const long MaximumAttachmentBytes = 1L * 1024 * 1024;

    /// <summary>All config files together may travel at most 8 MiB.</summary>
    public const long MaximumAttachmentTotalBytes = 8L * 1024 * 1024;

    private const int MaximumConfigFiles = 10_000;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>The versions are pinned, so these are the only origins an import may reach.</summary>
    private ShareSource[] DeclaredSources =>
        runtime.SourceDescriptor(pack)?.Origins
            .Select(origin => new ShareSource(
                origin.Prefix, origin.BaseUri, origin.Label))
            .ToArray() ?? [];

    private string SourceKind => runtime.SourceDescriptor(pack)?.Kind ?? pack.Source.Kind;

    /// <inheritdoc />
    public string GameId => _gameId;

    /// <inheritdoc />
    public string DisplayName => _displayName;

    /// <inheritdoc />
    public Task<IReadOnlyList<ShareLocalTarget>> ListTargetsAsync(
        CancellationToken ct = default)
    {
        // The registration view can answer the common "not installed" case without materializing
        // the pack body; only a pack with local content needs its full loader/profile document.
        if (_registration is { } registration && !runtime.HasLocalContent(registration))
            return Task.FromResult<IReadOnlyList<ShareLocalTarget>>([]);
        if (!runtime.HasLocalContent(pack))
            return Task.FromResult<IReadOnlyList<ShareLocalTarget>>([]);
        try
        {
            var context = runtime.InspectContext(pack, ct);
            var targets = context.Profiles.List()
                .Select(profile => new ShareLocalTarget(
                    GameId,
                    DisplayName,
                    TargetId(profile.Name),
                    profile.Name,
                    null,
                    profile.Active
                        ? $"{profile.Packages} package(s), {profile.Enabled} enabled; active"
                        : $"{profile.Packages} package(s), {profile.Enabled} enabled",
                    profile.Packages))
                .ToArray();
            return Task.FromResult<IReadOnlyList<ShareLocalTarget>>(targets);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // One unreadable pack must not hide every other game's targets.
            return Task.FromResult<IReadOnlyList<ShareLocalTarget>>([]);
        }
    }

    /// <inheritdoc />
    public Task<ShareCapture> CaptureAsync(
        ShareCaptureRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!string.IsNullOrWhiteSpace(request.Target.GameId)
            && !string.Equals(request.Target.GameId, GameId, StringComparison.Ordinal))
        {
            throw new ShareException(
                ShareCodes.ProfileNotFound,
                $"Target '{request.Target.Id}' does not belong to {DisplayName}.");
        }

        var requested = ParseTarget(request.Target.Id);
        var context = runtime.InspectContext(pack, ct);
        var profileName = requested ?? context.Profiles.ActiveName
            ?? throw new ShareException(
                ShareCodes.ProfileNotFound,
                $"Pack '{pack.Id}' has no active profile; name one as "
                + $"'{pack.Id}/<profile>'.");
        var document = ReadProfile(context.Profiles, profileName);
        var entries = new List<RecipeSharePackage>(document.Packages.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var package in document.Packages.OrderBy(item => item.Key, StringComparer.Ordinal))
        {
            if (!IsValidPackage(package.Namespace, package.Name, package.Version)
                || !seen.Add(package.Key))
            {
                throw new ShareException(
                    ShareCodes.InvalidProfile,
                    $"Profile '{profileName}' records an unsafe or duplicate package "
                    + $"'{package.Key}'.");
            }
            entries.Add(new RecipeSharePackage(
                package.Namespace, package.Name, package.Version, package.Enabled)
            {
                ModType = package.ModType,
                InstallRule = package.InstallRule,
                InstallChoices = package.InstallChoices,
                InstallPlanHash = package.InstallPlanHash,
                Priority = package.Priority,
            });
        }

        var notes = new List<string>();
        IReadOnlyList<ShareAttachment> attachments = request.IncludeUserFiles
            ? CaptureConfigs(context.Layout, profileName, notes)
            : [];
        var payload = new RecipeSharePayload(PayloadSchema, pack.Id, profileName, entries)
        {
            LoadOrder = ProfileOrder.Reconcile(document, document.LoadOrder),
        };
        var sourceKind = SourceKind;
        var manifestEntries = new List<ShareContentEntry>(entries.Count + attachments.Count);
        manifestEntries.AddRange(entries.Select(entry => new ShareContentEntry(
            entry.Key,
            entry.Key,
            ShareContentKinds.Mod,
            Version: entry.Version,
            Provider: sourceKind,
            ProjectId: entry.Key,
            FileId: entry.Version,
            Required: true,
            Source: sourceKind)));
        manifestEntries.AddRange(attachments.Select(attachment => new ShareContentEntry(
            attachment.Path,
            attachment.Path,
            ShareContentKinds.Override,
            Sha256: attachment.Sha256,
            Size: attachment.Size,
            Required: false,
            Source: sourceKind)));
        var manifest = new ShareContentManifest(
            manifestEntries.ToArray(),
            "exact",
            GameVersion: null,
            Loader: LoaderDetail());
        return Task.FromResult(new ShareCapture(
            new ShareGamePayload(PayloadKind, JsonSerializer.Serialize(payload, Json)),
            attachments,
            DeclaredSources,
            attachments.Sum(attachment => attachment.Size),
            notes.Count == 0 ? null : string.Join(" ", notes))
        {
            Manifest = manifest,
        });
    }

    /// <inheritdoc />
    public Task<SharePreview> PreviewAsync(
        SharePreviewRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var steps = new List<string>();
        var conflicts = new List<string>();
        var warnings = new List<string>();
        RecipeSharePayload? payload = null;
        try
        {
            payload = ReadPayload(request.Profile);
        }
        catch (ShareException exception)
        {
            conflicts.Add(exception.Message);
        }

        if (!string.Equals(request.Profile.GameId, GameId, StringComparison.Ordinal))
        {
            conflicts.Add(
                $"The profile names game '{request.Profile.GameId}', not '{GameId}'.");
        }

        string? profileName = null;
        if (payload is not null)
        {
            try
            {
                profileName = ParseTarget(request.LocalTargetId) ?? payload.ProfileName;
            }
            catch (ShareException exception)
            {
                conflicts.Add(exception.Message);
            }
        }

        LoaderLayout? localLayout = null;
        var local = profileName is null
            ? null
            : TryReadLocal(profileName, conflicts, out localLayout);
        var configs = SelectedAttachments(request.Profile, request.Include, request.Exclude);
        var preserveRefused = false;
        IReadOnlyList<ShareFileChange> files = [];
        if (payload is not null && profileName is not null)
        {
            var rows = new List<ShareFileChange>();
            var packageRows = ChangeRows(payload, local);
            rows.AddRange(packageRows);
            if (request.PreserveLocalAdditions)
            {
                var before = conflicts.Count;
                var previousDocument = request.Previous;
                var previous = previousDocument is null
                    ? null
                    : ReadPreviousPayloadForPreserve(previousDocument, conflicts);
                if (previous is not null)
                    AddRemovedManagedRows(previous, payload, rows);
                AnalyzePreserveLocalAdditions(
                    previousDocument,
                    previous,
                    payload,
                    profileName,
                    local,
                    localLayout,
                    request.Include,
                    request.Exclude,
                    configs,
                    conflicts,
                    warnings,
                    steps,
                    rows);
                if (conflicts.Count > before)
                    preserveRefused = true;
            }
            files = [.. rows, .. ConfigChangeRows(request.Profile, profileName, localLayout)];
            steps.Add(
                packageRows.Any(row => row.Change == ShareFileChanges.Add)
                    ? $"Create profile '{profileName}' and install the missing exact packages."
                    : $"Reuse profile '{profileName}' and keep matching packages.");
            if (payload.Packages.Count > 0)
            {
                steps.Add(
                    $"Download {payload.Packages.Count} exact package archive(s) from "
                    + $"{runtime.SourceDescriptor(pack)?.DisplayName ?? "the package source"}.");
            }
            if (request.Replace)
            {
                steps.Add(request.PreserveLocalAdditions
                    ? "Replace publisher-managed packages while preserving genuine local additions."
                    : "Replace the package set; packages not in the profile are removed.");
            }
            else if (request.PreserveLocalAdditions)
            {
                steps.Add(
                    "Apply the publisher's exact package set while preserving genuine local "
                    + "additions.");
            }
            else
            {
                steps.Add("Keep local packages that the shared profile does not name.");
            }
            if (configs.Count > 0)
            {
                steps.Add(
                    $"Write {configs.Count} config file(s) under the pack's config roots "
                    + "(user-data consent required).");
                ValidateAttachments(configs, warnings, conflicts);
            }
            steps.Add($"Activate profile '{profileName}'.");
        }

        var canApply = conflicts.Count == 0 && payload is not null;
        var summary = canApply
            ? $"Import '{payload!.ProfileName}' ({payload.Packages.Count} package(s)) into "
                + DisplayName + "."
            : $"The profile cannot be imported into {DisplayName} as it is.";
        return Task.FromResult(new SharePreview(
            canApply,
            summary,
            steps,
            request.Profile.Sources,
            0,
            conflicts,
            warnings)
        {
            Files = files,
            RequiresUserData = configs.Count > 0,
            PreserveLocalAdditionsSupported = true,
            RefusalCode = preserveRefused ? ShareCodes.PreserveConflict : null,
        });
    }

    /// <inheritdoc />
    public async Task<ShareApplyResult> ApplyAsync(
        ShareApplyRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!request.AllowWrite)
        {
            throw new ShareException(
                ShareCodes.WriteNotAllowed,
                "Local writes were not granted. Re-run with --allow-write to create or update "
                + "the profile.");
        }
        if (!string.Equals(request.Profile.GameId, GameId, StringComparison.Ordinal))
        {
            throw new ShareException(
                ShareCodes.ProfileNotFound,
                $"The profile names game '{request.Profile.GameId}', not '{GameId}'.");
        }

        var payload = ReadPayload(request.Profile);
        var selected = payload.Packages
            .Where(package => Selected(package.Key, request.Include, request.Exclude))
            .ToArray();
        if (selected.Length > 0 && !NetworkGranted(request))
        {
            throw new ShareException(
                ShareCodes.SourcesNotAllowed,
                $"The profile installs {selected.Length} package(s) from the package source, but "
                + "no network reach was granted. Re-run with --allow-network.");
        }

        var attachments = SelectedAttachments(
            request.Profile, request.Include, request.Exclude);
        if (attachments.Count > 0 && !request.AllowUserData)
        {
            throw new ShareException(
                ShareCodes.WriteNotAllowed,
                $"The profile carries {attachments.Count} config file(s), but user-data writes "
                + "were not granted. Re-run with --allow-user-data, or exclude those files.");
        }
        if (packages is null && (selected.Length > 0 || request.Replace))
        {
            throw new ShareException(
                ShareCodes.ApplyFailed,
                "Package installation is unavailable in this composition, so the exact package "
                + "set cannot be applied.");
        }

        var profileName = ResolveApplyName(
            request.LocalTargetId, request.LocalTargetName, payload.ProfileName);
        // Decode and validate every attachment before the profile or any package file is touched.
        var preparedAttachments = PrepareAttachments(attachments, profileName);
        var context = runtime.InspectContext(pack, ct);
        var existed = context.Profiles.List().Any(
            profile => string.Equals(profile.Name, profileName, StringComparison.Ordinal));
        var preserve = request.PreserveLocalAdditions;
        IReadOnlyList<InstalledPackage> extras = [];
        var applied = new List<string>();
        var warnings = new List<string>();
        if (preserve)
        {
            var conflicts = new List<string>();
            var preserveWarnings = new List<string>();
            var preserveSteps = new List<string>();
            var preserveRows = new List<ShareFileChange>();
            ProfileDocument? local = null;
            if (existed)
            {
                try
                {
                    local = ReadProfile(context.Profiles, profileName);
                }
                catch (ShareException exception)
                {
                    conflicts.Add(
                        $"Local profile '{profileName}' is unreadable: {exception.Message}");
                }
            }
            var previousDocument = request.Previous;
            var previous = previousDocument is null
                ? null
                : ReadPreviousPayloadForPreserve(previousDocument, conflicts);
            extras = AnalyzePreserveLocalAdditions(
                previousDocument,
                previous,
                payload,
                profileName,
                local,
                context.Layout,
                request.Include,
                request.Exclude,
                attachments,
                conflicts,
                preserveWarnings,
                preserveSteps,
                preserveRows);
            if (conflicts.Count > 0)
            {
                throw new ShareException(
                    ShareCodes.PreserveConflict,
                    "Refusing to update while preserving local additions: "
                    + string.Join("; ", conflicts));
            }
            warnings.AddRange(preserveWarnings);
        }
        var targetId = TargetId(profileName);

        if (packages is not null)
        {
            var preserveKeys = preserve
                ? extras.Select(package => package.Key)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase)
                : null;
            Action<IReadOnlyDictionary<string, IReadOnlyList<PackageFile>>>? verify =
                preserve && extras.Count > 0
                    ? pending => VerifyPreservePackageCollisions(extras, pending)
                    : null;
            var change = await packages.ApplyExactAsync(
                pack,
                profileName,
                selected.Select(package => new RecipePackagePin(
                    package.Namespace, package.Name, package.Version, package.Enabled)
                {
                    Choices = package.InstallChoices,
                    InstallPlanHash = package.InstallPlanHash,
                    Priority = package.Priority,
                }).ToArray(),
                preserve ? false : request.Replace,
                ct,
                choices: null,
                retainOnly: preserveKeys,
                verify: verify).ConfigureAwait(false);
            if (!change.Succeeded)
            {
                return new ShareApplyResult(
                    false,
                    targetId,
                    $"Applying the exact package set failed"
                        + (string.IsNullOrWhiteSpace(change.Code) ? string.Empty : $" ({change.Code})")
                        + $": {change.Detail}",
                    applied,
                    [.. warnings, .. change.Warnings]);
            }
            applied.AddRange(change.Packages.Select(item => $"package:{item}"));
            warnings.AddRange(change.Warnings);
        }
        else if (!existed)
        {
            context.Profiles.Create(profileName);
        }
        applied.AddRange(extras.Select(package => $"preserved:{package.Key}"));
        if (request.Replace && payload.LoadOrder.Count > 0)
        {
            var selectedKeys = selected
                .Select(package => package.Key)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (payload.LoadOrder.All(selectedKeys.Contains))
            {
                try
                {
                    _ = context.Profiles.SetLoadOrder(profileName, payload.LoadOrder);
                }
                catch (Exception exception) when (exception is IOException
                    or InvalidDataException
                    or InvalidOperationException)
                {
                    warnings.Add("Load order was not applied: " + exception.Message);
                }
            }
        }
        applied.Insert(0, $"profile:{profileName}:{(existed ? "reused" : "created")}");

        if (preparedAttachments.Count > 0)
        {
            var writes = preparedAttachments
                .Select(attachment => new ProfileFileWrite(
                    $"profiles/{profileName}/{attachment.Path}", attachment.Bytes))
                .ToArray();
            await context.Profiles.ApplyAsync(
                new ProfileChange(profileName, writes, []), ct).ConfigureAwait(false);
            applied.AddRange(preparedAttachments.Select(attachment =>
                $"config:{attachment.Path}"));
        }

        if (context.Layout.GameDirectory is { } game && Directory.Exists(game))
        {
            try
            {
                context.Profiles.Activate(profileName, adopt: false);
                applied.Add($"profile:{profileName}:active");
            }
            catch (Exception exception) when (exception is IOException
                or UnauthorizedAccessException
                or InvalidOperationException)
            {
                warnings.Add("The profile was written but not activated: " + exception.Message);
            }
        }
        else
        {
            warnings.Add(
                "The game is not installed; the profile was written but cannot be linked yet.");
        }

        return new ShareApplyResult(
            true,
            targetId,
            $"Imported '{profileName}' ({selected.Length} package(s), {attachments.Count} "
                + "config file(s)).",
            applied,
            warnings);
    }

    /// <inheritdoc />
    public Task<string?> FingerprintAsync(string localTargetId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(localTargetId);
        string? name;
        try
        {
            name = ParseTarget(localTargetId);
        }
        catch (ShareException)
        {
            return Task.FromResult<string?>(null);
        }
        if (name is null)
        {
            try
            {
                name = runtime.InspectContext(pack, ct).Profiles.ActiveName;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                return Task.FromResult<string?>(null);
            }
        }
        if (name is null)
            return Task.FromResult<string?>(null);
        try
        {
            var profiles = runtime.InspectContext(pack, ct).Profiles;
            if (!profiles.List().Any(profile => string.Equals(
                    profile.Name, name, StringComparison.Ordinal)))
            {
                return Task.FromResult<string?>(null);
            }
            var document = ReadProfile(profiles, name);
            var canonical = new StringBuilder();
            canonical.Append("pack:").Append(pack.Id).Append('\n');
            canonical.Append("profile:").Append(name).Append('\n');
            foreach (var package in document.Packages.OrderBy(
                item => item.Key, StringComparer.Ordinal))
            {
                canonical
                    .Append("package:")
                    .Append(package.Key)
                    .Append('|')
                    .Append(package.Version)
                    .Append('|')
                    .Append(package.Enabled ? "enabled" : "disabled")
                    .Append('\n');
                foreach (var file in package.Files.OrderBy(
                    item => item.Path, StringComparer.Ordinal))
                {
                    canonical
                        .Append("file:")
                        .Append(file.Path)
                        .Append('|')
                        .Append(file.Sha256)
                        .Append('\n');
                }
            }
            return Task.FromResult<string?>(
                Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical.ToString()))));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return Task.FromResult<string?>(null);
        }
    }

    private string LoaderDetail()
    {
        var family = runtime.LoaderFamily(pack);
        return family is null
            ? pack.Loader.Package.Version
            : $"{family.Label} {pack.Loader.Package.Version}";
    }

    private string TargetId(string profileName) =>
        RecipeContent.CanonicalInstanceId(pack, profileName);

    /// <summary>A bare pack id means its active profile; a prefixed id names one profile.</summary>
    private string? ParseTarget(string? targetId)
    {
        if (string.IsNullOrWhiteSpace(targetId))
            return null;
        var text = targetId.Trim();
        var slash = text.IndexOf('/', StringComparison.Ordinal);
        if (slash < 0)
        {
            if (string.Equals(text, pack.Id, StringComparison.Ordinal))
                return null;
            return RequireProfileName(text);
        }
        var id = text[..slash];
        var name = text[(slash + 1)..];
        if (!string.Equals(id, pack.Id, StringComparison.Ordinal))
        {
            throw new ShareException(
                ShareCodes.ProfileNotFound,
                $"Target '{text}' belongs to pack '{id}', not '{pack.Id}'.");
        }
        return RequireProfileName(name);
    }

    private string ResolveApplyName(
        string? targetId, string? localTargetName, string payloadProfile)
    {
        var parsed = ParseTarget(targetId);
        if (parsed is not null)
            return parsed;
        // A bare pack id (or no id) names the active profile for a capture, but an import may
        // create a differently named target. Prefer the caller's name, then the profile's own.
        return string.IsNullOrWhiteSpace(localTargetName)
            ? payloadProfile
            : RequireProfileName(localTargetName);
    }

    private static string RequireProfileName(string? name)
    {
        var reason = "the name is empty";
        if (name is null || !PathSafety.TryFileStem(name, 64, out reason))
        {
            throw new ShareException(
                ShareCodes.ProfileNotFound,
                $"'{name}' is not a valid profile name: {reason}");
        }
        return name;
    }

    private ProfileDocument ReadProfile(IContentProfiles profiles, string name)
    {
        try
        {
            return profiles.Read(name);
        }
        catch (FileNotFoundException exception)
        {
            throw new ShareException(ShareCodes.ProfileNotFound, exception.Message);
        }
        catch (Exception exception) when (exception is IOException
            or InvalidDataException
            or JsonException
            or ArgumentException)
        {
            throw new ShareException(ShareCodes.InvalidProfile, exception.Message);
        }
    }

    private ProfileDocument? TryReadLocal(
        string? profileName,
        List<string> conflicts,
        out LoaderLayout? layout)
    {
        layout = null;
        if (profileName is null)
            return null;
        try
        {
            var context = runtime.InspectContext(pack);
            layout = context.Layout;
            return context.Profiles.List().Any(profile => string.Equals(
                    profile.Name, profileName, StringComparison.Ordinal))
                ? ReadProfile(context.Profiles, profileName)
                : null;
        }
        catch (ShareException exception) when (exception.Code == ShareCodes.ProfileNotFound)
        {
            return null;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            conflicts.Add($"Local profile '{profileName}' is unreadable: {exception.Message}");
            return null;
        }
    }

    private IReadOnlyList<ShareFileChange> ChangeRows(
        RecipeSharePayload payload,
        ProfileDocument? local)
    {
        var rows = new List<ShareFileChange>(payload.Packages.Count);
        foreach (var package in payload.Packages)
        {
            var existing = local?.Packages.FirstOrDefault(item => string.Equals(
                item.Key, package.Key, StringComparison.OrdinalIgnoreCase));
            string change;
            string? reason = null;
            if (existing is null)
            {
                change = ShareFileChanges.Add;
            }
            else if (!string.Equals(
                    existing.Version, package.Version, StringComparison.Ordinal)
                || existing.Enabled != package.Enabled)
            {
                change = ShareFileChanges.Update;
                reason = $"local {existing.Version}"
                    + (existing.Enabled ? ", enabled" : ", disabled");
            }
            else
            {
                change = ShareFileChanges.Keep;
            }
            rows.Add(new ShareFileChange(
                package.Key,
                change,
                package.Key,
                package.Version,
                0,
                true,
                pack.Trusted,
                reason));
        }
        return rows;
    }

    private RecipeSharePayload ReadPayload(ShareProfileDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (!string.Equals(document.Payload.Kind, PayloadKind, StringComparison.Ordinal))
        {
            throw new ShareException(
                ShareCodes.InvalidProfile,
                $"The profile carries '{document.Payload.Kind}', not the '{PayloadKind}' payload "
                + "this recipes adapter writes.");
        }
        RecipeSharePayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<RecipeSharePayload>(
                document.Payload.Json, Json);
        }
        catch (JsonException exception)
        {
            throw new ShareException(
                ShareCodes.InvalidProfile,
                "The recipes share payload is not readable: " + exception.Message);
        }
        if (payload is null)
        {
            throw new ShareException(
                ShareCodes.InvalidProfile,
                "The recipes share payload is empty.");
        }
        if (payload.Schema != PayloadSchema)
        {
            throw new ShareException(
                ShareCodes.InvalidProfile,
                $"The recipes share payload schema {payload.Schema} is not {PayloadSchema}.");
        }
        if (!string.Equals(payload.PackId, pack.Id, StringComparison.Ordinal))
        {
            throw new ShareException(
                ShareCodes.InvalidProfile,
                $"The profile imports pack '{payload.PackId}', not '{pack.Id}'.");
        }
        if (!PathSafety.TryFileStem(payload.ProfileName, 64, out var nameReason))
        {
            throw new ShareException(
                ShareCodes.InvalidProfile,
                $"The recipes share payload names an unsafe profile: {nameReason}");
        }
        if (payload.Packages is null)
        {
            throw new ShareException(
                ShareCodes.InvalidProfile,
                "The recipes share payload names no package list.");
        }
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var package in payload.Packages)
        {
            if (package is null
                || !IsValidPackage(package.Namespace, package.Name, package.Version)
                || !seen.Add(package.Key))
            {
                throw new ShareException(
                    ShareCodes.InvalidProfile,
                    $"The recipes share payload has an unsafe or duplicate package "
                    + $"'{package?.Key}'.");
            }
            foreach (var choice in package.InstallChoices)
            {
                var parts = choice.Split('=', 2);
                if (parts.Length != 2 || parts[0].Length == 0 || parts[1].Length == 0)
                {
                    throw new ShareException(
                        ShareCodes.InvalidProfile,
                        $"The recipes share payload has an invalid install choice on "
                        + $"'{package.Key}'.");
                }
            }
        }
        if (payload.LoadOrder is { } order)
        {
            var seenOrder = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var key in order)
            {
                if (!seen.Contains(key) || !seenOrder.Add(key))
                {
                    throw new ShareException(
                        ShareCodes.InvalidProfile,
                        $"The recipes share payload has an unknown or duplicate load-order "
                        + $"entry '{key}'.");
                }
            }
        }
        return payload;
    }

    private static bool IsValidPackage(string? packageNamespace, string? name, string? version) =>
        PackageSpec.TryParse(
            $"{packageNamespace}/{name}@{version}", out _);

    private IReadOnlyList<ShareAttachment> CaptureConfigs(
        LoaderLayout layout,
        string profileName,
        List<string> notes)
    {
        var roots = runtime.ConfigRoots(pack);
        var profileRoot = layout.ProfileRoot(profileName);
        var attachments = new List<ShareAttachment>();
        long total = 0;
        foreach (var configRoot in roots)
        {
            if (!PathSafety.TryRelative(configRoot, out var root))
                continue;
            var directory = PathSafety.CombineWithin(profileRoot, root);
            if (!Directory.Exists(directory) || IsLink(directory))
                continue;
            foreach (var file in EnumerateFiles(directory).OrderBy(
                path => path, StringComparer.Ordinal))
            {
                var relative = Path.GetRelativePath(directory, file).Replace('\\', '/');
                if (!PathSafety.TryRelative($"{root}/{relative}", out var attachmentPath))
                    continue;
                var info = new FileInfo(file);
                if (info.LinkTarget is not null)
                    continue;
                if (info.Length > MaximumAttachmentBytes)
                {
                    notes.Add(
                        $"Skipped '{attachmentPath}': larger than "
                        + $"{MaximumAttachmentBytes} bytes.");
                    continue;
                }
                if (attachments.Count >= MaximumConfigFiles
                    || total + info.Length > MaximumAttachmentTotalBytes)
                {
                    notes.Add(
                        $"Stopped after {attachments.Count} config file(s) at the "
                        + $"{MaximumAttachmentTotalBytes}-byte profile budget.");
                    break;
                }
                var bytes = File.ReadAllBytes(file);
                if (bytes.LongLength != info.Length)
                {
                    notes.Add($"Skipped '{attachmentPath}': the file changed while it was read.");
                    continue;
                }
                var digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
                total += bytes.LongLength;
                attachments.Add(new ShareAttachment(
                    attachmentPath,
                    digest,
                    bytes.LongLength,
                    Convert.ToBase64String(bytes)));
            }
        }
        return attachments;
    }

    private IReadOnlyList<ShareFileChange> ConfigChangeRows(
        ShareProfileDocument document,
        string? profileName,
        LoaderLayout? layout)
    {
        var attachments = document.Attachments ?? [];
        var rows = new List<ShareFileChange>(attachments.Count);
        foreach (var attachment in attachments)
        {
            var change = ShareFileChanges.Add;
            string? reason = null;
            if (layout is not null
                && profileName is not null
                && PathSafety.TryRelative(attachment.Path, out var relative))
            {
                try
                {
                    var path = PathSafety.CombineWithin(
                        layout.ProfileRoot(profileName), relative);
                    if (File.Exists(path))
                    {
                        var digest = Convert.ToHexStringLower(
                            SHA256.HashData(File.ReadAllBytes(path)));
                        if (string.Equals(
                                digest, attachment.Sha256, StringComparison.OrdinalIgnoreCase))
                        {
                            change = ShareFileChanges.Keep;
                        }
                        else
                        {
                            change = ShareFileChanges.Update;
                            reason = "local file differs";
                        }
                    }
                }
                catch (Exception exception) when (exception is IOException
                    or UnauthorizedAccessException
                    or InvalidOperationException)
                {
                    change = ShareFileChanges.Update;
                    reason = "local file is unreadable: " + exception.Message;
                }
            }
            rows.Add(new ShareFileChange(
                attachment.Path,
                change,
                attachment.Path,
                null,
                attachment.Size,
                false,
                pack.Trusted,
                reason));
        }
        return rows;
    }

    private IReadOnlyList<ShareAttachment> SelectedAttachments(
        ShareProfileDocument document,
        IReadOnlyList<string>? include,
        IReadOnlyList<string>? exclude) =>
        (document.Attachments ?? [])
            .Where(attachment => Selected(attachment.Path, include, exclude))
            .ToArray();

    private IReadOnlyList<(string Path, byte[] Bytes)> PrepareAttachments(
        IReadOnlyList<ShareAttachment> attachments,
        string profileName)
    {
        if (attachments.Count == 0)
            return [];
        if (attachments.Count > MaximumConfigFiles)
        {
            throw new ShareException(
                ShareCodes.InvalidProfile,
                $"The profile carries more than {MaximumConfigFiles} config files.");
        }
        long total = 0;
        var targets = new HashSet<string>(StringComparer.Ordinal);
        var prepared = new List<(string Path, byte[] Bytes)>(attachments.Count);
        foreach (var attachment in attachments)
        {
            if (!IsConfigPath(attachment.Path, out _))
            {
                throw new ShareException(
                    ShareCodes.InvalidProfile,
                    $"Attachment '{attachment.Path}' is not under a pack config root.");
            }
            var bytes = DecodeAttachment(attachment);
            total += bytes.LongLength;
            if (total > MaximumAttachmentTotalBytes)
            {
                throw new ShareException(
                    ShareCodes.InvalidProfile,
                    "The config attachments are larger than the "
                    + $"{MaximumAttachmentTotalBytes}-byte budget.");
            }
            var target = $"profiles/{profileName}/{attachment.Path}";
            if (!targets.Add(target))
            {
                throw new ShareException(
                    ShareCodes.InvalidProfile,
                    $"Attachment '{attachment.Path}' appears more than once.");
            }
            prepared.Add((attachment.Path, bytes));
        }
        return prepared;
    }

    private void ValidateAttachments(
        IReadOnlyList<ShareAttachment> attachments,
        List<string> warnings,
        List<string> conflicts)
    {
        if (attachments.Count > MaximumConfigFiles)
        {
            conflicts.Add(
                $"The profile carries more than {MaximumConfigFiles} config files.");
            return;
        }
        long total = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var attachment in attachments)
        {
            if (!seen.Add(attachment.Path))
            {
                conflicts.Add($"Attachment '{attachment.Path}' appears more than once.");
                continue;
            }
            if (!IsConfigPath(attachment.Path, out _))
            {
                conflicts.Add(
                    $"Attachment '{attachment.Path}' is outside the pack's config roots.");
                continue;
            }
            if (attachment.Data is null)
            {
                conflicts.Add($"Attachment '{attachment.Path}' has no bytes.");
                continue;
            }
            try
            {
                var bytes = Convert.FromBase64String(attachment.Data);
                if (bytes.LongLength != attachment.Size)
                {
                    conflicts.Add(
                        $"Attachment '{attachment.Path}' is {bytes.LongLength} bytes but "
                        + $"declares {attachment.Size}.");
                    continue;
                }
                if (bytes.LongLength > MaximumAttachmentBytes)
                {
                    conflicts.Add(
                        $"Attachment '{attachment.Path}' is larger than "
                        + $"{MaximumAttachmentBytes} bytes.");
                    continue;
                }
                total += bytes.LongLength;
                if (total > MaximumAttachmentTotalBytes)
                {
                    conflicts.Add(
                        "The config attachments are larger than the "
                        + $"{MaximumAttachmentTotalBytes}-byte budget.");
                    break;
                }
                var digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
                if (!string.Equals(digest, attachment.Sha256, StringComparison.Ordinal))
                {
                    conflicts.Add(
                        $"Attachment '{attachment.Path}' does not match its SHA-256.");
                }
            }
            catch (FormatException)
            {
                conflicts.Add($"Attachment '{attachment.Path}' is not valid base64.");
            }
        }
        if (total > 0)
            warnings.Add("Config files overwrite the same paths in the target profile.");
    }

    private byte[] DecodeAttachment(ShareAttachment attachment)
    {
        if (attachment.Data is null)
        {
            throw new ShareException(
                ShareCodes.InvalidProfile,
                $"Attachment '{attachment.Path}' has no bytes.");
        }
        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(attachment.Data);
        }
        catch (FormatException)
        {
            throw new ShareException(
                ShareCodes.InvalidProfile,
                $"Attachment '{attachment.Path}' is not valid base64.");
        }
        if (bytes.LongLength != attachment.Size)
        {
            throw new ShareException(
                ShareCodes.InvalidProfile,
                $"Attachment '{attachment.Path}' is {bytes.LongLength} bytes but declares "
                + $"{attachment.Size}.");
        }
        if (bytes.LongLength > MaximumAttachmentBytes)
        {
            throw new ShareException(
                ShareCodes.InvalidProfile,
                $"Attachment '{attachment.Path}' is larger than "
                + $"{MaximumAttachmentBytes} bytes.");
        }
        var digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
        if (!string.Equals(digest, attachment.Sha256, StringComparison.Ordinal))
        {
            throw new ShareException(
                ShareCodes.InvalidProfile,
                $"Attachment '{attachment.Path}' does not match its SHA-256.");
        }
        return bytes;
    }

    private bool IsConfigPath(string path, out string root)
    {
        root = string.Empty;
        if (!PathSafety.TryRelative(path, out var normalized)
            || !string.Equals(normalized, path, StringComparison.Ordinal))
        {
            return false;
        }
        var roots = runtime.ConfigRoots(pack);
        foreach (var candidate in roots)
        {
            if (!PathSafety.TryRelative(candidate, out var normalizedRoot))
                continue;
            if (path.StartsWith(normalizedRoot + "/", StringComparison.Ordinal))
            {
                root = normalizedRoot;
                return true;
            }
        }
        return false;
    }

    private RecipeSharePayload? ReadPreviousPayloadForPreserve(
        ShareProfileDocument previous, List<string> conflicts)
    {
        try
        {
            return ReadPayload(previous);
        }
        catch (ShareException exception)
        {
            conflicts.Add(
                "The previously applied profile cannot be checked for local additions: "
                + exception.Message);
            return null;
        }
    }

    private void AddRemovedManagedRows(
        RecipeSharePayload previous, RecipeSharePayload incoming, List<ShareFileChange> rows)
    {
        var incomingKeys = incoming.Packages
            .Where(package => !RecipePackageService.IsLoader(
                pack, package.Namespace, package.Name))
            .Select(package => package.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var package in previous.Packages)
        {
            if (RecipePackageService.IsLoader(pack, package.Namespace, package.Name)
                || incomingKeys.Contains(package.Key))
            {
                continue;
            }
            rows.Add(new ShareFileChange(
                package.Key,
                ShareFileChanges.Remove,
                package.Key,
                package.Version,
                0,
                true,
                pack.Trusted,
                "publisher no longer names this package"));
        }
    }

    private IReadOnlyList<InstalledPackage> AnalyzePreserveLocalAdditions(
        ShareProfileDocument? previousDocument,
        RecipeSharePayload? previous,
        RecipeSharePayload incoming,
        string profileName,
        ProfileDocument? local,
        LoaderLayout? layout,
        IReadOnlyList<string>? include,
        IReadOnlyList<string>? exclude,
        IReadOnlyList<ShareAttachment> selectedAttachments,
        List<string> conflicts,
        List<string> warnings,
        List<string> steps,
        List<ShareFileChange> rows)
    {
        void Conflict(string message)
        {
            if (!conflicts.Contains(message))
                conflicts.Add(message);
        }

        if (previousDocument is not null && previous is null)
            return [];
        if (previousDocument is not null)
        {
            if (local is null || layout is null)
            {
                Conflict(
                    $"Local profile '{profileName}' is missing or unreadable; refusing to "
                    + "preserve local additions on an unknown target.");
                return [];
            }
            VerifyPreviousManaged(
                previousDocument, previous!, profileName, local, layout, include, exclude,
                Conflict);
        }
        if (local is null || layout is null)
            return [];

        var incomingKeys = incoming.Packages
            .Where(package => !RecipePackageService.IsLoader(
                pack, package.Namespace, package.Name))
            .Select(package => package.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var previousKeys = previous?.Packages
            .Where(package => !RecipePackageService.IsLoader(
                pack, package.Namespace, package.Name))
            .Select(package => package.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase)
            ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var managedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var extras = new List<InstalledPackage>();
        foreach (var package in local.Packages)
        {
            if (RecipePackageService.IsLoader(pack, package.Namespace, package.Name))
                continue;
            if (previousKeys.Contains(package.Key))
            {
                foreach (var file in package.Files)
                    managedPaths.Add(file.Path);
                continue;
            }
            if (incomingKeys.Contains(package.Key))
            {
                Conflict(
                    $"Local package '{package.Key}' collides with a package the incoming "
                    + "profile manages; refusing to preserve across a collision.");
                continue;
            }
            extras.Add(package);
        }

        var attachmentPaths = selectedAttachments
            .Select(attachment => attachment.Path)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var extra in extras)
        {
            foreach (var file in extra.Files)
            {
                if (attachmentPaths.Contains(file.Path))
                {
                    Conflict(
                        $"Local extra package '{extra.Key}' owns '{file.Path}', which the "
                        + "incoming profile also writes as a config file; refusing the collision.");
                }
                if (managedPaths.Contains(file.Path))
                {
                    Conflict(
                        $"Local extra package '{extra.Key}' owns '{file.Path}', which a "
                        + "publisher-managed package also owns; refusing the collision.");
                }
            }
        }

        CheckAttachmentCollisions(
            previousDocument, profileName, layout, include, exclude, selectedAttachments,
            Conflict);

        if (extras.Count > 0)
        {
            steps.Add(
                $"Keep {extras.Count} genuine local extra package(s): "
                + string.Join(", ", extras.Select(package => package.Key)) + ".");
            foreach (var extra in extras)
            {
                rows.Add(new ShareFileChange(
                    extra.Key,
                    ShareFileChanges.Preserve,
                    extra.Key,
                    extra.Version,
                    0,
                    false,
                    false,
                    "local addition kept"));
            }
            warnings.Add("Local extra packages will be kept untouched.");
        }
        return extras;
    }

    private void VerifyPreviousManaged(
        ShareProfileDocument previousDocument,
        RecipeSharePayload previous,
        string profileName,
        ProfileDocument local,
        LoaderLayout layout,
        IReadOnlyList<string>? include,
        IReadOnlyList<string>? exclude,
        Action<string> conflict)
    {
        foreach (var package in previous.Packages)
        {
            if (RecipePackageService.IsLoader(pack, package.Namespace, package.Name))
                continue;
            var localPackage = local.Packages.FirstOrDefault(candidate =>
                string.Equals(candidate.Key, package.Key, StringComparison.OrdinalIgnoreCase));
            if (localPackage is null)
            {
                conflict(
                    $"Managed package '{package.Key}' was deleted locally; refusing to update "
                    + "over deleted managed mods.");
                continue;
            }
            if (!string.Equals(localPackage.Version, package.Version, StringComparison.Ordinal))
            {
                conflict(
                    $"Managed package '{package.Key}' changed locally from {package.Version} "
                    + $"to {localPackage.Version}; refusing to overwrite managed mods.");
                continue;
            }
            if (localPackage.Enabled != package.Enabled)
            {
                conflict(
                    $"Managed package '{package.Key}' changed its enabled state locally; "
                    + "refusing to overwrite managed mods.");
                continue;
            }
            VerifyManagedPackageFiles(localPackage, profileName, layout, conflict);
        }

        foreach (var attachment in previousDocument.Attachments)
        {
            if (!Selected(attachment.Path, include, exclude))
                continue;
            if (!PathSafety.TryRelative(attachment.Path, out var relative)
                || !string.Equals(relative, attachment.Path, StringComparison.Ordinal))
            {
                conflict(
                    $"Managed config '{attachment.Path}' has an unsafe path; refusing to update.");
                continue;
            }
            var target = PathSafety.CombineWithin(layout.ProfileRoot(profileName), relative);
            if (Directory.Exists(target))
            {
                conflict(
                    $"Managed config '{attachment.Path}' is now a directory locally; refusing "
                    + "to overwrite changed managed configs.");
                continue;
            }
            if (!File.Exists(target))
            {
                conflict(
                    $"Managed config '{attachment.Path}' was deleted locally; refusing to update "
                    + "over deleted managed configs.");
                continue;
            }
            var digest = TryDigest(target);
            if (digest is null)
            {
                conflict(
                    $"Managed config '{attachment.Path}' is unreadable locally; refusing to "
                    + "overwrite changed managed configs.");
                continue;
            }
            if (!string.Equals(digest, attachment.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                conflict(
                    $"Managed config '{attachment.Path}' changed locally; refusing to overwrite "
                    + "changed managed configs.");
            }
        }
    }

    private void VerifyManagedPackageFiles(
        InstalledPackage package,
        string profileName,
        LoaderLayout layout,
        Action<string> conflict)
    {
        foreach (var file in package.Files)
        {
            var relative = string.IsNullOrEmpty(file.ShadowPath) ? file.Path : file.ShadowPath;
            if (!PathSafety.TryRelative(relative, out var normalized)
                || !string.Equals(normalized, relative, StringComparison.Ordinal))
            {
                conflict(
                    $"Managed file '{file.Path}' of package '{package.Key}' has an unsafe "
                    + "path; refusing to update.");
                continue;
            }
            string target;
            try
            {
                target = PathSafety.CombineWithin(layout.ProfileRoot(profileName), normalized);
            }
            catch (Exception exception) when (exception is PathSafetyException
                or ArgumentException
                or NotSupportedException)
            {
                conflict(
                    $"Managed file '{file.Path}' of package '{package.Key}' cannot be read: "
                    + exception.Message);
                continue;
            }
            if (!File.Exists(target))
            {
                conflict(
                    $"Managed file '{file.Path}' of package '{package.Key}' was deleted locally; "
                    + "refusing to update over deleted managed mods.");
                continue;
            }
            var digest = TryDigest(target);
            if (digest is null)
            {
                conflict(
                    $"Managed file '{file.Path}' of package '{package.Key}' is unreadable "
                    + "locally; refusing to update over changed managed mods.");
                continue;
            }
            if (!string.Equals(digest, file.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                conflict(
                    $"Managed file '{file.Path}' of package '{package.Key}' changed locally; "
                    + "refusing to update over changed managed mods.");
            }
        }
    }

    private void CheckAttachmentCollisions(
        ShareProfileDocument? previousDocument,
        string profileName,
        LoaderLayout layout,
        IReadOnlyList<string>? include,
        IReadOnlyList<string>? exclude,
        IReadOnlyList<ShareAttachment> selectedAttachments,
        Action<string> conflict)
    {
        var previousPaths = previousDocument?.Attachments
            .Where(attachment => Selected(attachment.Path, include, exclude))
            .Select(attachment => attachment.Path)
            .ToHashSet(StringComparer.OrdinalIgnoreCase)
            ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var attachment in selectedAttachments)
        {
            if (!PathSafety.TryRelative(attachment.Path, out var relative)
                || !string.Equals(relative, attachment.Path, StringComparison.Ordinal))
            {
                continue;
            }
            var target = PathSafety.CombineWithin(layout.ProfileRoot(profileName), relative);
            if (Directory.Exists(target))
            {
                conflict(
                    $"Config path '{attachment.Path}' already exists locally as a directory; "
                    + "refusing the collision.");
                continue;
            }
            if (!File.Exists(target))
                continue;
            var digest = TryDigest(target);
            if (digest is not null
                && string.Equals(digest, attachment.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (previousPaths.Contains(attachment.Path))
                continue;
            conflict(
                $"Config path '{attachment.Path}' already holds local contents the profile does "
                + "not own; refusing to overwrite a local addition.");
        }
    }

    private static void VerifyPreservePackageCollisions(
        IReadOnlyList<InstalledPackage> extras,
        IReadOnlyDictionary<string, IReadOnlyList<PackageFile>> pending)
    {
        var incoming = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (packageKey, files) in pending)
        {
            foreach (var file in files)
                incoming.TryAdd(file.Path, packageKey);
        }
        foreach (var extra in extras)
        {
            foreach (var file in extra.Files)
            {
                if (incoming.TryGetValue(file.Path, out var incomingKey))
                {
                    throw new ShareException(
                        ShareCodes.PreserveConflict,
                        $"Local extra package '{extra.Key}' owns '{file.Path}', which incoming "
                        + $"package '{incomingKey}' also writes; refusing the collision.");
                }
            }
        }
    }

    private static string? TryDigest(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            return Convert.ToHexStringLower(SHA256.HashData(stream));
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException
            or ArgumentException)
        {
            return null;
        }
    }

    private static bool Selected(
        string id,
        IReadOnlyList<string>? include,
        IReadOnlyList<string>? exclude) =>
        (include is null || include.Count == 0
            || include.Contains(id, StringComparer.OrdinalIgnoreCase))
        && !(exclude?.Contains(id, StringComparer.OrdinalIgnoreCase) ?? false);

    private bool NetworkGranted(ShareApplyRequest request)
    {
        if (request.Sources.Any)
        {
            return DeclaredSources.All(source =>
                request.Sources.Allows(source.Prefix));
        }
        return request.AllowNetwork;
    }

    private static IEnumerable<string> EnumerateFiles(string root)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            if (IsLink(directory))
                continue;
            foreach (var child in Directory.EnumerateDirectories(directory))
            {
                if (!IsLink(child))
                    pending.Push(child);
            }
            foreach (var file in Directory.EnumerateFiles(directory))
            {
                if (!IsLink(file))
                    yield return file;
            }
        }
    }

    private static bool IsLink(string path) =>
        (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0
        || new FileInfo(path).LinkTarget is not null
        || new DirectoryInfo(path).LinkTarget is not null;
}

/// <summary>The pack-owned part of a shared profile: one profile's exact package identities.</summary>
internal sealed record RecipeSharePayload(
    int Schema,
    string PackId,
    string ProfileName,
    IReadOnlyList<RecipeSharePackage> Packages)
{
    /// <summary>The profile's explicit load order, when the family records one.</summary>
    public IReadOnlyList<string> LoadOrder { get; init; } = [];
}

/// <summary>One exact package identity and the enabled state the profile recorded.</summary>
internal sealed record RecipeSharePackage(
    string Namespace,
    string Name,
    string Version,
    bool Enabled)
{
    /// <summary>The canonical <c>Namespace/Name</c> key.</summary>
    [JsonIgnore]
    public string Key => $"{Namespace}/{Name}";

    /// <summary>Provider mod type, when the source profile recorded one.</summary>
    public string ModType { get; init; } = string.Empty;

    /// <summary>Provider install rule, when the source profile recorded one.</summary>
    public string InstallRule { get; init; } = string.Empty;

    /// <summary>Recorded headless install answers, as group=value lines.</summary>
    public IReadOnlyList<string> InstallChoices { get; init; } = [];

    /// <summary>The provider plan hash recorded with the package, empty when no rule computed
    /// one.</summary>
    public string InstallPlanHash { get; init; } = string.Empty;

    /// <summary>The materialization priority the source profile recorded.</summary>
    public int Priority { get; init; }
}

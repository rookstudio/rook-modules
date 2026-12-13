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
    private async Task<ProductCommandResult> ComponentListAsync(
        LibraryComponentListInput input,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var catalog = ComponentCatalogLoader.Load(options);
        var channel = string.IsNullOrWhiteSpace(input.Channel)
            ? null
            : input.Channel.Trim().ToLowerInvariant();
        if (channel is not null && channel is not ("stable" or "preview" or "legacy"))
        {
            return ProductCommandResult.Refusal(
                ComponentErrors.Invalid, "Component channel must be stable, preview or legacy.");
        }
        var installed = await managedComponents.ListAsync(ct).ConfigureAwait(false);
        var entries = catalog.Entries
            .Where(entry => channel is null || entry.Channel.Equals(channel, StringComparison.Ordinal))
            .ToArray();
        var views = new List<ComponentView>();
        foreach (var entry in entries)
        {
            var record = installed.FirstOrDefault(component =>
                component.Id.Equals(entry.Id, StringComparison.Ordinal));
            views.Add(new ComponentView(
                entry.Id,
                entry.Kind,
                entry.Version,
                record is not null,
                record?.Files.Count ?? 0,
                record?.Bytes ?? entry.Bytes,
                record?.Root,
                entry.Url,
                entry.Channel));
        }

        foreach (var record in installed.Where(component =>
            (channel is null || component.Channel.Equals(channel, StringComparison.Ordinal))
            && entries.All(entry => !entry.Id.Equals(component.Id, StringComparison.Ordinal))))
        {
            views.Add(new ComponentView(
                record.Id,
                record.Kind,
                record.Version,
                true,
                record.Files.Count,
                record.Bytes,
                record.Root,
                record.SourceUrl,
                record.Channel));
        }

        views = views
            .OrderBy(view => view.Kind, StringComparer.Ordinal)
            .ThenBy(view => view.Version, StringComparer.Ordinal)
            .ThenBy(view => view.Id, StringComparer.Ordinal)
            .ToList();
        var rows = views.Select(view => new[]
        {
            ProductPresentation.Cell(view.Id, Emphasis.Muted),
            ProductPresentation.Cell(view.Kind, Emphasis.Info),
            ProductPresentation.Cell(view.Channel, Emphasis.Muted),
            ProductPresentation.Cell(view.Version),
            ProductPresentation.Cell(view.Installed ? "installed" : "available",
                view.Installed ? Emphasis.Positive : Emphasis.Muted),
            ProductPresentation.Cell(
                view.Files == 0 ? "—" : view.Files.ToString(CultureInfo.InvariantCulture),
                Emphasis.Muted),
            ProductPresentation.Cell(view.Root ?? "not downloaded", Emphasis.Muted),
        }).ToArray();
        var fields = new List<ResultField>
        {
            new("Components", views.Count.ToString(CultureInfo.InvariantCulture)),
            new("Installed", views.Count(view => view.Installed)
                .ToString(CultureInfo.InvariantCulture)),
            new("DXVK", views.Count(view => view.Kind == ComponentKinds.Dxvk)
                .ToString(CultureInfo.InvariantCulture)),
            new("VKD3D", views.Count(view => view.Kind == ComponentKinds.Vkd3d)
                .ToString(CultureInfo.InvariantCulture)),
            new("Channel", channel ?? "all"),
        };
        var table = new TableSection(
            ["Id", "Kind", "Channel", "Version", "State", "Files", "Path"], rows)
        {
            Title = "DXVK and VKD3D components",
        };
        var view = new PresentationView(
        [
            new FieldsSection(
                fields.Select(field => PresentedField.Of(field.Label, field.Value)).ToArray())
            {
                Title = "Components",
            },
            table,
        ]);
        return new RichProductResult(
            true, fields, view,
            new ComponentListResult(views, views.Count(item => item.Installed)));
    }

    private async Task<ProductCommandResult> ComponentInstallAsync(
        LibraryComponentInstallInput input,
        CancellationToken ct)
    {
        var entry = ComponentCatalogLoader.Resolve(options, input.Id, input.Channel);
        if (entry is null)
        {
            return ProductCommandResult.Refusal(
                ComponentErrors.CatalogEntryNotFound,
                $"No DXVK/VKD3D catalog entry matches '{input.Id}'. Run 'rl library component list'.");
        }

        var existing = await managedComponents.GetAsync(entry.Id, ct).ConfigureAwait(false);
        if (existing is not null && !input.Replace)
        {
            return ProductCommandResult.Refusal(
                ComponentErrors.Duplicate,
                $"Component '{entry.Id}' is already downloaded. Pass --replace to reinstall it.");
        }

        var bytes = entry.Bytes.ToString(CultureInfo.InvariantCulture);
        if (!input.Yes)
        {
            var previewFields = new List<ResultField>
            {
                new("Action", "component.install"),
                new("Id", entry.Id),
                new("Kind", entry.Kind),
                new("Channel", entry.Channel),
                new("Version", entry.Version),
                new("URL", entry.Url),
                new("Bytes", bytes),
                new("Consent", "Re-run with --yes to download and verify the component."),
                new("Next", $"rl library component install {entry.Id} --yes"),
            };
            return new RichProductResult(
                true, previewFields, ProductPanel("Component preview", previewFields),
                new ManagedComponentActionResult(
                    false, true, "component.install", entry.Kind, entry.Id, null, null,
                    null, 0, entry.Bytes, null, null, null,
                    $"rl library component install {entry.Id} --yes"));
        }

        ManagedComponent component;
        try
        {
            component = await ManagedComponentInstaller.InstallAsync(
                entry.Id,
                entry.Kind,
                entry.Version,
                entry.Url,
                entry.Hash,
                entry.HashAlgorithm,
                ManagedComponentPaths.Root(options),
                ManagedComponentPaths.Cache(options),
                input.Replace,
                ct,
                entry.Channel).ConfigureAwait(false);
        }
        catch (ComponentException exception)
        {
            return ProductCommandResult.Refusal(exception.Code, exception.Message);
        }

        try
        {
            if (existing is null)
            {
                if (!await managedComponents.TryAddAsync(component, ct).ConfigureAwait(false))
                {
                    throw new ComponentException(
                        ComponentErrors.Duplicate,
                        $"Component '{entry.Id}' appeared while it was being installed.");
                }
            }
            else
            {
                await managedComponents.SaveAsync(component, ct).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is ComponentException or IOException
            or UnauthorizedAccessException)
        {
            try
            {
                ManagedComponentInstaller.Remove(
                    component, ManagedComponentPaths.Root(options));
            }
            catch (ComponentException)
            {
                // The install record was not written; the directory cleanup is best effort.
            }

            return ProductCommandResult.Refusal(
                ComponentErrors.InstallFailed,
                $"The component was downloaded but its record could not be written: {exception.Message}");
        }

        var fields = new List<ResultField>
        {
            new("Action", "component.install"),
            new("Id", component.Id),
            new("Kind", component.Kind),
            new("Channel", component.Channel),
            new("Version", component.Version),
            new("Files", component.Files.Count.ToString(CultureInfo.InvariantCulture)),
            new("Bytes", component.Bytes.ToString(CultureInfo.InvariantCulture)),
            new("Root", component.Root),
            new("Next", "rl library component list"),
        };
        return new RichProductResult(
            true, fields, ProductPanel("Component installed", fields),
            new ManagedComponentActionResult(
                true, false, "component.install", component.Kind, component.Id, null, null,
                null, component.Files.Count, component.Bytes, null, null, null,
                "rl library component list"));
    }

    private async Task<ProductCommandResult> ComponentRemoveAsync(
        LibraryComponentRemoveInput input,
        CancellationToken ct)
    {
        var components = await managedComponents.ListAsync(ct).ConfigureAwait(false);
        var component = components.FirstOrDefault(item =>
            item.Id.Equals(input.Id, StringComparison.Ordinal));
        if (component is null)
        {
            var kind = ComponentKinds.Normalize(input.Id);
            component = ComponentKinds.IsKnown(kind)
                ? components.Where(item => item.Kind == kind)
                    .OrderByDescending(item => VersionKey(item.Version))
                    .FirstOrDefault()
                : null;
        }

        if (component is null)
        {
            return ProductCommandResult.Refusal(
                ComponentErrors.NotFound,
                $"Managed component '{input.Id}' is not downloaded. Run 'rl library component list'.");
        }

        if (!input.Yes)
        {
            var previewFields = new List<ResultField>
            {
                new("Action", "component.remove"),
                new("Id", component.Id),
                new("Kind", component.Kind),
                new("Version", component.Version),
                new("Root", component.Root),
                new("Consent", "Re-run with --yes to delete the managed component copy."),
                new("Next", $"rl library component remove {component.Id} --yes"),
            };
            return new RichProductResult(
                true, previewFields, ProductPanel("Component remove preview", previewFields),
                new ManagedComponentActionResult(
                    false, true, "component.remove", component.Kind, component.Id, null, null,
                    null, component.Files.Count, component.Bytes, null, null, null,
                    $"rl library component remove {component.Id} --yes"));
        }

        try
        {
            ManagedComponentInstaller.Remove(
                component, ManagedComponentPaths.Root(options));
        }
        catch (ComponentException exception)
        {
            return ProductCommandResult.Refusal(exception.Code, exception.Message);
        }

        if (!await managedComponents.DeleteAsync(component.Id, ct).ConfigureAwait(false))
        {
            return ProductCommandResult.Refusal(
                ComponentErrors.RemoveFailed,
                $"Component '{component.Id}' was deleted but its record could not be removed.");
        }

        var fields = new List<ResultField>
        {
            new("Action", "component.remove"),
            new("Id", component.Id),
            new("Kind", component.Kind),
            new("Root", component.Root),
            new("Next", "rl library component list"),
        };
        return new RichProductResult(
            true, fields, ProductPanel("Component removed", fields),
            new ManagedComponentActionResult(
                true, false, "component.remove", component.Kind, component.Id, null, null,
                null, component.Files.Count, component.Bytes, null, null, null,
                "rl library component list"));
    }

    private async Task<ProductCommandResult> ComponentApplyAsync(
        LibraryComponentApplyInput input,
        CancellationToken ct)
    {
        var kind = ComponentKinds.Normalize(input.Kind);
        if (!ComponentKinds.IsKnown(kind))
        {
            return ProductCommandResult.Refusal(
                ComponentErrors.Invalid, "Component kind must be dxvk or vkd3d.");
        }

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
                ComponentErrors.PrefixMissing,
                "The selected profile has no prefix. Set --prefix before applying a component.");
        }

        if (LibraryRunner.Kind(profile) is not (LibraryRunnerKinds.Wine
            or LibraryRunnerKinds.Proton))
        {
            return ProductCommandResult.Refusal(
                ComponentErrors.PrefixUnsupported,
                "DXVK/VKD3D components require a wine or proton profile.");
        }

        PrefixLayout layout;
        try
        {
            layout = PrefixComponents.ReadLayout(profile.Prefix);
        }
        catch (ComponentException exception)
        {
            return ProductCommandResult.Refusal(exception.Code, exception.Message);
        }

        var installed = await managedComponents.ListAsync(ct).ConfigureAwait(false);
        ManagedComponent? component;
        if (!string.IsNullOrWhiteSpace(input.Component))
        {
            component = installed.FirstOrDefault(item =>
                item.Id.Equals(input.Component.Trim(), StringComparison.Ordinal));
        }
        else
        {
            component = installed.Where(item => item.Kind == kind)
                .OrderByDescending(item => VersionKey(item.Version))
                .FirstOrDefault();
        }

        if (component is null)
        {
            return ProductCommandResult.Refusal(
                ComponentErrors.NotFound,
                $"No {kind} component is downloaded. Run 'rl library component install {kind} --yes'.");
        }

        if (component.Kind != kind)
        {
            return ProductCommandResult.Refusal(
                ComponentErrors.Invalid,
                $"Component '{component.Id}' is {component.Kind}, not {kind}.");
        }

        PrefixComponentRecord? existing;
        try
        {
            existing = PrefixComponents.Find(layout.Prefix, kind);
        }
        catch (ComponentException exception)
        {
            return ProductCommandResult.Refusal(exception.Code, exception.Message);
        }

        if (existing is not null)
        {
            return ProductCommandResult.Refusal(
                ComponentErrors.AlreadyApplied,
                $"{kind} is already applied to this prefix. Run 'rl library component revert "
                + $"{id} {kind} --yes' first.");
        }

        var selected = component.Files
            .Where(file => layout.Destination(file.Arch) is not null)
            .ToArray();
        if (selected.Length == 0)
        {
            return ProductCommandResult.Refusal(
                ComponentErrors.PrefixUnsupported,
                $"No {kind} files match the {layout.Arch} prefix.");
        }

        var previous = new Dictionary<string, string?>(StringComparer.Ordinal);
        var next = new Dictionary<string, string>(
            profile.DllOverridesOrEmpty, StringComparer.Ordinal);
        foreach (var file in selected)
        {
            var dll = Path.GetFileNameWithoutExtension(file.Name);
            if (!previous.ContainsKey(dll))
            {
                previous[dll] = profile.DllOverridesOrEmpty.TryGetValue(dll, out var value)
                    ? value
                    : null;
            }

            next[dll] = PrefixComponents.OverrideValue;
        }

        var appliedOverrides = selected
            .Select(file => Path.GetFileNameWithoutExtension(file.Name))
            .Distinct(StringComparer.Ordinal)
            .ToDictionary(name => name, _ => PrefixComponents.OverrideValue, StringComparer.Ordinal);
        var applyCommand = ComponentApplyCommand(id, kind, profile.Id, component.Id);
        if (!input.Yes)
        {
            var previewFields = new List<ResultField>
            {
                new("Action", "component.apply"),
                new("Game", game.Name),
                new("Profile", profile.Id),
                new("Prefix", layout.Prefix),
                new("Arch", layout.Arch),
                new("Component", component.Id),
                new("Files", selected.Length.ToString(CultureInfo.InvariantCulture)),
                new("Overrides", JoinOverrides(appliedOverrides)),
                new("Consent", "Re-run with --yes to copy DLLs and update the profile."),
                new("Next", applyCommand),
            };
            return new RichProductResult(
                true, previewFields, ProductPanel("Component apply preview", previewFields),
                new ManagedComponentActionResult(
                    false, true, "component.apply", kind, component.Id, id, profile.Id,
                    layout.Prefix, selected.Length, component.Bytes, null, null, null,
                    applyCommand));
        }

        var updated = await UpdateProfileAsync(
            id,
            profile.Id,
            _ => next,
            ct).ConfigureAwait(false);
        if (updated is null)
        {
            return ProductCommandResult.Refusal(
                ComponentErrors.ApplyFailed,
                "The profile could not be updated before applying the component.");
        }

        PrefixComponentRecord record;
        try
        {
            record = PrefixComponents.Apply(layout, component, previous, appliedOverrides);
        }
        catch (ComponentException exception)
        {
            await RestoreOverridesAsync(
                id, profile.Id, previous, appliedOverrides, ct).ConfigureAwait(false);
            return ProductCommandResult.Refusal(exception.Code, exception.Message);
        }

        var refreshed = await repository.GetAsync(id, ct).ConfigureAwait(false) ?? game;
        var refreshedProfile = refreshed.FindProfile(profile.Id) ?? profile;
        var status = new PrefixComponentStatus(
            id,
            profile.Id,
            layout.Prefix,
            true,
            true,
            layout.Arch,
            PrefixComponents.Status(layout.Prefix),
            OverrideLines(next),
            $"{record.Version} {kind} applied to the {layout.Arch} prefix.");
        var fields = new List<ResultField>
        {
            new("Action", "component.apply"),
            new("Game", game.Name),
            new("Profile", profile.Id),
            new("Prefix", layout.Prefix),
            new("Arch", layout.Arch),
            new("Component", component.Id),
            new("Files", record.Files.Count.ToString(CultureInfo.InvariantCulture)),
            new("Overrides", JoinOverrides(appliedOverrides)),
            new("Next", ComponentStatusCommand(id, refreshedProfile.Id)),
        };
        return new RichProductResult(
            true, fields, ProductPanel("Component applied", fields), status);
    }

    private async Task<ProductCommandResult> ComponentRevertAsync(
        LibraryComponentRevertInput input,
        CancellationToken ct)
    {
        var kind = ComponentKinds.Normalize(input.Kind);
        if (!ComponentKinds.IsKnown(kind))
        {
            return ProductCommandResult.Refusal(
                ComponentErrors.Invalid, "Component kind must be dxvk or vkd3d.");
        }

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
                ComponentErrors.PrefixMissing,
                "The selected profile has no prefix.");
        }

        PrefixLayout layout;
        try
        {
            layout = PrefixComponents.ReadLayout(profile.Prefix);
        }
        catch (ComponentException exception)
        {
            return ProductCommandResult.Refusal(exception.Code, exception.Message);
        }

        PrefixComponentRecord? existing;
        try
        {
            existing = PrefixComponents.Find(layout.Prefix, kind);
        }
        catch (ComponentException exception)
        {
            return ProductCommandResult.Refusal(exception.Code, exception.Message);
        }

        if (existing is null)
        {
            return ProductCommandResult.Refusal(
                ComponentErrors.NotApplied,
                $"{kind} is not applied to this prefix.");
        }

        var revertCommand = ComponentRevertCommand(id, kind, profile.Id);
        if (!input.Yes)
        {
            var previewFields = new List<ResultField>
            {
                new("Action", "component.revert"),
                new("Game", game.Name),
                new("Profile", profile.Id),
                new("Prefix", layout.Prefix),
                new("Component", existing.ComponentId),
                new("Files", existing.Files.Count.ToString(CultureInfo.InvariantCulture)),
                new("Consent", "Re-run with --yes to restore the previous DLLs."),
                new("Next", revertCommand),
            };
            return new RichProductResult(
                true, previewFields, ProductPanel("Component revert preview", previewFields),
                new ManagedComponentActionResult(
                    false, true, "component.revert", kind, existing.ComponentId, id, profile.Id,
                    layout.Prefix, existing.Files.Count, 0, null, null, null, revertCommand));
        }

        PrefixComponentRecord record;
        try
        {
            record = PrefixComponents.Revert(layout.Prefix, kind);
        }
        catch (ComponentException exception)
        {
            return ProductCommandResult.Refusal(exception.Code, exception.Message);
        }

        var restored = await RestoreOverridesAsync(
            id,
            profile.Id,
            record.PreviousOverrides,
            record.AppliedOverrides,
            ct).ConfigureAwait(false);
        if (restored is null)
        {
            return ProductCommandResult.Refusal(
                ComponentErrors.RevertFailed,
                "DLL files were restored, but the profile overrides could not be updated.");
        }

        var restoredProfile = restored.FindProfile(profile.Id) ?? profile;
        var status = new PrefixComponentStatus(
            id,
            profile.Id,
            layout.Prefix,
            true,
            true,
            layout.Arch,
            PrefixComponents.Status(layout.Prefix),
            OverrideLines(restoredProfile.DllOverridesOrEmpty),
            $"{record.Version} {kind} reverted from the {layout.Arch} prefix.");
        var fields = new List<ResultField>
        {
            new("Action", "component.revert"),
            new("Game", game.Name),
            new("Profile", profile.Id),
            new("Prefix", layout.Prefix),
            new("Component", record.ComponentId),
            new("Files", record.Files.Count.ToString(CultureInfo.InvariantCulture)),
            new("Next", ComponentStatusCommand(id, profile.Id)),
        };
        return new RichProductResult(
            true, fields, ProductPanel("Component reverted", fields), status);
    }

    private async Task<ProductCommandResult> ComponentStatusAsync(
        LibraryComponentStatusInput input,
        CancellationToken ct)
    {
        var id = input.Id.Trim();
        var game = await repository.GetAsync(id, ct).ConfigureAwait(false);
        if (game is null)
            return NotFound(id);
        var profile = game.FindProfile(input.Profile);
        if (profile is null)
            return ProfileNotFound(input.Profile ?? "");
        var overrides = OverrideLines(profile.DllOverridesOrEmpty);
        var prefix = profile.Prefix;
        var status = new PrefixComponentStatus(
            id,
            profile.Id,
            prefix,
            false,
            false,
            null,
            [],
            overrides,
            "No prefix is configured for this profile.");
        if (!string.IsNullOrWhiteSpace(prefix))
        {
            var fullPrefix = Path.GetFullPath(prefix);
            var prefixExists = Directory.Exists(fullPrefix);
            status = new PrefixComponentStatus(
                id,
                profile.Id,
                fullPrefix,
                prefixExists,
                false,
                null,
                [],
                overrides,
                prefixExists
                    ? $"The prefix is not initialized: {fullPrefix}."
                    : $"The prefix does not exist: {fullPrefix}.");
            if (prefixExists)
            {
                try
                {
                    var layout = PrefixComponents.ReadLayout(fullPrefix);
                    IReadOnlyList<PrefixComponentView> components;
                    string summary;
                    try
                    {
                        components = PrefixComponents.Status(layout.Prefix);
                        summary = components.Count == 0
                            ? "The prefix is initialized; no DXVK/VKD3D component is applied."
                            : $"{components.Count} component(s) applied to the {layout.Arch} prefix.";
                    }
                    catch (ComponentException exception)
                    {
                        components = [];
                        summary = $"The prefix is initialized, but the component manifest is "
                            + $"unreadable: {exception.Message}";
                    }

                    status = new PrefixComponentStatus(
                        id,
                        profile.Id,
                        layout.Prefix,
                        true,
                        true,
                        layout.Arch,
                        components,
                        overrides,
                        summary);
                }
                catch (ComponentException exception)
                {
                    status = new PrefixComponentStatus(
                        id,
                        profile.Id,
                        fullPrefix,
                        true,
                        false,
                        null,
                        [],
                        overrides,
                        exception.Message);
                }
            }
        }

        var rows = status.Components.Select(component => new[]
        {
            ProductPresentation.Cell(component.Kind, Emphasis.Info),
            ProductPresentation.Cell(component.ComponentId, Emphasis.Muted),
            ProductPresentation.Cell(component.Version),
            ProductPresentation.Cell(
                component.Files.ToString(CultureInfo.InvariantCulture), Emphasis.Muted),
            ProductPresentation.Cell(
                component.AppliedAt.ToString("u", CultureInfo.InvariantCulture),
                Emphasis.Muted),
        }).ToArray();
        var fields = new List<ResultField>
        {
            new("Action", "component.status"),
            new("Game", game.Name),
            new("Profile", profile.Id),
            new("Prefix", status.Prefix ?? "none"),
            new("Arch", status.Arch ?? "unknown"),
            new("Initialized", status.Initialized ? "yes" : "no"),
            new("Components", status.Components.Count.ToString(CultureInfo.InvariantCulture)),
            new("DLL overrides", JoinOverrides(status.DllOverrides)),
            new("State", status.Summary),
        };
        var view = new PresentationView(
        [
            new FieldsSection(
                fields.Select(field => PresentedField.Of(field.Label, field.Value)).ToArray())
            {
                Title = "Prefix components",
            },
            new TableSection(
                ["Kind", "Component", "Version", "Files", "Applied"], rows)
            {
                Title = "Installed components",
            },
        ]);
        return new RichProductResult(true, fields, view, status);
    }

}

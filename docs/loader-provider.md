# Loader providers and install plans

Status: **current for the compiled provider contract**. Owner: rook-modules. Read next:
[game-packs.md](game-packs.md), [../modules/Re.Module.Recipes/README.md](../modules/Re.Module.Recipes/README.md),
[../../rook/workspace/provider-roadmap.md](../../rook/workspace/provider-roadmap.md).

A game pack selects a loader primitive. A loader provider owns what that primitive means: the
loader archive allowlist, the profile shape, the archive-to-profile install plan, the mod type, the
log and config facts, and any generated profile files such as a load-order document. Recipes never
switches on a family name; it resolves the primitive through `LoaderFamilyRegistry`.

This is the extension point for arbitrary loaders. Adding a loader does not edit Recipes, the pack
schema, or the official generator. It adds a provider module and packs that name its primitives.

## Contract

`Re.GameFamilies.Loaders` exposes the provider surface in `LoaderFamilies.cs`,
`PackageInstallPlan.cs` and `ProviderInstallRules.cs`.

| Member | Meaning |
|---|---|
| `LoaderFamily.Primitive` / `.Family` / `.ProfilePrimitive` | Pack-selectable ids. The registry rejects a duplicate primitive and keeps the conflict visible. |
| `Preloader`, `BaseRoots`, `LogPaths`, `ConfigRoots` | Exact loader-owned facts. A pack's allowlist must include the preloader and stay inside the declared roots. |
| `ProfileContentRoot`, `ProfileContentDirectories`, `ConfigRelativePath` | The profile shape and the config file a new profile seeds. The root may be a nested relative path such as `Northstar/R2Northstar`; directories stay single tokens. |
| `InstallRules` | Ordered compiled rules that claim an archive and return a `LoaderInstallPlan`. |
| `Map` | Legacy fallback for a provider that predates rules. New providers should supply a rule. |
| `ActivationWrites` | Family-owned profile files derived from the profile document, such as a load-order file. |
| `SupportsLoadOrder` | Whether the family consumes an explicit order. A surface refuses order edits when false. |

`ILoaderFamilyProvider.ContractVersion` is checked at registration. An unknown version is a typed
`LoaderFamilyRejection`, not a half-read provider; the registry keeps the rejection visible through
`PackVocabulary.ProviderErrors()`.

## Loader launcher and wrapper roots

A loader may ship its own launcher instead of injecting only through a top-level proxy. The pack
declares that one executable in `loader.launcher`; `LoaderOptions` permits exactly that path to be
an executable and the runtime starts it when the loader is installed:

```json
"loader": {
  "primitive": "northstar.loader",
  "rootFolder": "",
  "launcher": "Northstar/NorthstarLauncher.exe",
  "topLevelFiles": [],
  "allowedPaths": ["Northstar/NorthstarLauncher.exe", "Northstar/R2Northstar/Northstar.dll"]
}
```

The launcher must be in `allowedPaths`, must end in `.exe`, and is the only `.exe` a top-level
loader file may name. A wrapped loader may have no top-level files at all: Northstar keeps its
launcher and runtime under `Northstar/`, so the preloader is the usability gate and the archive
root is empty. `launch.default` may be `loader`; without the loader the runtime falls back to the
pack's platform game executable when one exists.

A family whose loader ships built-in files under the same directory as user content sets
`LoaderFamily.MergeProfileContent = true`. Activation then copies each enabled package file into
the game tree instead of linking the whole directory. The profile stores a merge manifest, removes
only bytes it still owns, refuses a loader-built-in target, and leaves a user-edited copy in place.

## Install rule chain

A rule is compiled provider code:

```csharp
new LoaderInstallRule(
    "example.standard",
    "example.mod",
    priority: 100,
    (zip, request, warnings) =>
    {
        var entries = ArchiveReader.Read(zip);
        if (!entries.Any(entry => entry.Path.EndsWith("/manifest.json", StringComparison.Ordinal)))
            return null; // this archive is not my dialect

        if (!request.Choices.TryGetValue("variant", out var variant))
        {
            return new LoaderInstallPlan(
                "example.standard",
                "example.mod",
                [],
                [new InstallChoiceGroup(
                    "variant",
                    "Loader variant",
                    [new InstallChoiceOption("a", "Variant A"),
                     new InstallChoiceOption("b", "Variant B")])],
                []);
        }

        return new LoaderInstallPlan(
            "example.standard",
            "example.mod",
            [new PackageFile($"Example/Mods/{request.Name}-{variant}.dll", bytes)],
            [],
            []);
    });
```

Rules run by `Priority` descending, then declaration order. The first non-null proposal wins.
Returning `null` means "not my archive"; returning a proposal means "I own this package". The
runtime refuses a proposal that writes an unsafe relative path, writes the same path twice, or
returns files and unresolved choices together.

`ProviderInstallRules` supplies two compiled factories so a provider does not reimplement the
common dialects:

```csharp
using Re.GameFamilies.Loaders;

var configured = family with
{
    InstallRules =
    [
        ProviderInstallRules.FomodInstallRule(
            "example.fomod",
            "example.fomod.mod",
            priority: 200,
            gameVersion: "1.4.0",
            mapDestination: destination => $"BepInEx/plugins/Example/{destination}"),
        ProviderInstallRules.ManualInstallRule(
            "example.manual",
            "example.manual.mod",
            [new ManualInstallMapping("Mod", "BepInEx/plugins")],
            priority: 10),
    ],
};
```

`FomodInstallRule` claims an archive with `fomod/ModuleConfig.xml`. With no answers it returns the
FOMOD groups that still need an answer as `InstallChoiceGroup`s; with answers it reads the selected
sources from the same archive bytes and preserves `LoaderInstallPlan.PlanHash`. It refuses a
selected source the archive does not carry with `LoaderInstallPlanException.InvalidPlan`. The
optional destination mapping receives the FOMOD destination and returns a provider-relative
profile path. File dependencies use `LoaderInstallRequest.Inventory` (an optional read-only
`IInstalledFileInventory`): explicit `Missing`/`Inactive`/`Active` states resolve them, while an
absent inventory or `Unknown` observation warns and leaves the dependency unresolved rather than
guessing; Recipes builds the inventory from the current profile and observed game tree.

`ManualInstallRule` maps literal archive prefixes to profile-relative target prefixes, skips
directories and archive-root documentation, and refuses an unsafe target. It returns `null` when
no entry matches, so it can sit after a more specific rule. Neither factory adds a pack field: the
mapping is compiled provider code.

A plan with choices and no files is a request for explicit headless answers. `recipe mods plan`
returns the resolved rows, files, `RuleId`, `ModType`, `Installer`, `PlanHash` and choice groups
without writing a profile:

```text
rl recipe mods plan pack Author/Mod --allow-network
```

`recipe mods install` takes the answers as a semicolon-separated `group=value` list:

```text
rl recipe mods install pack Author/Mod --choices "variant=b" --allow-network --allow-write
```

The exact answers are stored with the installed package as `installChoices`; a profile export,
profile share, update and reinstall can replay them without a UI. The plan's `RuleId`, `ModType`,
answers and `PlanHash` are persisted in the profile document (schema 2). They are metadata, not a
second path or a pack rule language. Update replays each package's own answers; one package's
answers are never applied to another.

## Profile schema 2

The profile document adds:

```json
{
  "schemaVersion": 2,
  "name": "default",
  "loadOrder": ["Author/First", "Author/Second"],
  "packages": [
    {
      "namespace": "Author",
      "name": "First",
      "version": "1.0.0",
      "enabled": true,
      "installRule": "example.standard",
      "modType": "example.mod",
      "installChoices": ["variant=b"],
      "installPlanHash": "9f2c...",
      "priority": 0,
      "files": [
        {
          "path": "BepInEx/plugins/Example/shared.dll",
          "sha256": "9f2c...",
          "shadowPath": ".rook/shadow/Author-Second/BepInEx/plugins/Example/shared.dll"
        }
      ]
    }
  ]
}
```

Schema 1 is read and normalized in memory; a schema other than 1 or 2 is refused. `loadOrder` is
complete over the enabled packages when non-empty. `SetLoadOrder` refuses a disabled package, a
duplicate and a list that omits an enabled package. Enabling, disabling or removing a package
reconciles the stored order and never leaves a stale key.

Two packages may record the same target path. While at least one owner is enabled, exactly one
record is the materialized winner and has an empty `shadowPath`; every other record keeps its
bytes at the deterministic
`.rook/shadow/<Namespace-Name>/<target>` path, which is never linked into the game. The winner is
chosen by `priority` descending, then the effective load order, later wins (declaration order is
the fallback). `ContentProfiles` materializes that winner on every profile write: it places the
winner's bytes at the target (reading its shadow when the record has one), captures a displaced
winner into its shadow so a later toggle restores it, and leaves a target in place when every
owner is disabled. A user-edited target is left in place and never deleted. Profile export carries `priority` and `shadowPath`; profile share carries
`priority` but re-downloads package bytes instead of shipping shadows.

An activation writer receives the profile with a complete effective order and returns
`ProfileFileWrite` entries in the same journaled write as `profile.json`. A loader that consumes
`Plugins.txt`, `ModsConfig.xml` or another order file renders it here; Recipes does not know the
format.

`recipe mods order PACK` prints the active order. Set it with `--order` and both `--allow-write`
and `--yes`:

```text
rl recipe mods order pack
rl recipe mods order pack --order "Author/First,Author/Second" --allow-write --yes
```

The platform `IContentEdit` path implements `ReorderAsync` and `SortAsync` only when the family
declares `SupportsLoadOrder`. Sort is dependency-first and deterministic; a cycle is refused.
`ContentEditView.Order`/`.Sort` expose the capability so a GUI does not invent an order action.

## Adding a loader

1. Create a module under `rook-modules/modules/Re.Module.<Loader>` with
   `[assembly: LauncherModuleContract(ModuleContract.Version)]` and `minHostApi: 3`.
2. Reference `Re.GameFamilies.Loaders` (and `Re.Module.Sdk` for the module surface). The family
   library is module-owned; the launcher base does not reference it.
3. Implement `ILoaderFamilyProvider`, register it from `Register(IModuleBuilder)` with
   `builder.Services.Provide(LoaderFamilyRegistry.FromProviders(...))` or merge into the existing
   registry for a multi-provider module.
4. Add a pack whose `family`, `loader.primitive`, `profile.primitive` and `requires.primitives`
   match the descriptor. The pack still carries only data: the loader archive pin, allowlist,
   roots, profile shape values and launch mode.
5. Add provider tests: rule selection, a choice-required plan followed by an answered plan, unsafe
   path refusal, profile shape, and any activation file.

No Recipes change is required. A pack whose provider module is absent stays visible with a
provider diagnostic; effectful operations are refused until the provider is registered.

## Current limits

- The pack schema remains data-only. A provider compiles its rules; a pack cannot carry a rule,
  script, regex, glob or arbitrary destination.
- FOMOD and manual mapping are provider responsibilities, but no longer provider boilerplate:
  `ProviderInstallRules` compiles both dialects over the neutral `Re.GameKit` FOMOD planner,
  including optional installed-file inventory evaluation for FOMOD file dependencies.
  `recipe mods plan` exposes the `InstallChoiceGroup`s as data. The desktop Add Mod sheet renders
  them and starts `recipe mods install --choices`; other surfaces still need to answer the same
  groups and replay the answers as `installChoices`.
- Profiles materialize one winner per contested path with a per-package shadow store. A winning
  record has an empty `shadowPath`; a losing record keeps its bytes under `.rook/shadow/` and is
  restored when the winner is disabled or removed. The winner is `priority` descending, then later
  load order. The store only deletes bytes it placed: a target whose digest does not match the
  recorded winner is kept. Load order settles ties; it is not a per-file override language.
- Mod types are recorded metadata. Deployment is still the family profile layout; a future
  deployment engine can route by `ModType`.
- The family libraries are module-owned projects. A third-party provider currently references the
  provider contract project (or a local package feed); a published family-contract NuGet feed is
  not yet part of the SDK release. Do not describe the current line as a stable third-party ABI.

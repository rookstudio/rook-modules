Status: **current for the compiled provider contract**.
Owner: rook-modules.
Read next:
[game-packs.md](game-packs.md), [../modules/Re.Module.Recipes/README.md](../modules/Re.Module.Recipes/README.md),
[../../rook/workspace/provider-roadmap.md](../../rook/workspace/provider-roadmap.md).

# Loader providers and install plans

A game pack selects a loader primitive; a loader provider owns its meaning: archive allowlist,
profile shape, archive-to-plan mapping, mod type, log/config facts and generated profile files.
Recipes resolves primitives through `LoaderFamilyRegistry` and never switches on family names.
Adding a loader does not edit Recipes, the pack schema or the official generator.

## Contract

`Re.GameFamilies.Loaders` exposes `LoaderFamilies.cs`, `PackageInstallPlan.cs` and `ProviderInstallRules.cs`.

| Member | Meaning |
|---|---|
| `LoaderFamily.Primitive` / `.Family` / `.ProfilePrimitive` | Pack-selectable ids; registry rejects duplicates and keeps conflict visible. |
| `Preloader`, `BaseRoots`, `LogPaths`, `ConfigRoots` | Exact loader facts; allowlist must include preloader and stay in declared roots. |
| `ProfileContentRoot`, `ProfileContentDirectories`, `ConfigRelativePath` | Profile shape and seeded config file; root may be nested (e.g. `Northstar/R2Northstar`), directories single tokens. |
| `InstallRules` | Ordered compiled rules claiming an archive and returning `LoaderInstallPlan`. |
| `Map` | Legacy fallback for pre-rule providers; new providers supply a rule. |
| `ActivationWrites` | Family-owned files derived from profile (e.g. order file), written with `profile.json`. |
| `SupportsLoadOrder` | Whether the loader consumes explicit order in addition to Rook's deployment order. |

`ILoaderFamilyProvider.ContractVersion` is checked at registration; unknown versions yield typed `LoaderFamilyRejection` visible via `PackVocabulary.ProviderErrors()`.

### Launcher, wrapper roots and merged profiles

A loader may ship one executable in `loader.launcher` (in `allowedPaths`, ends `.exe`, only `.exe` a top-level file may name); `LoaderOptions` permits exactly that path and the runtime starts it when installed. Wrapped loaders may have no top-level files (Northstar keeps launcher/runtime under `Northstar/`, marker is the usability gate, archive root empty). `launch.default: loader` falls back to the platform game executable when no loader exists.

Families whose loader ships built-ins beside user content set `LoaderFamily.MergeProfileContent = true`: activation copies each enabled package file into the game tree instead of linking a whole directory. The profile stores a merge manifest, removes only bytes it still owns, refuses a loader-built-in target, and leaves user-edited copies untouched.

## Install rule chain

Rules are compiled provider code returning `LoaderInstallPlan`; run by `Priority` descending then declaration order; first non-null wins. `null` means "not my archive"; a proposal means "I own this package". Runtime refuses proposals with unsafe relative paths, duplicate paths, or files+unresolved choices together.

```csharp
new LoaderInstallRule("example.standard", "example.mod", priority: 100,
    (zip, request, warnings) => { /* read archive; return null or LoaderInstallPlan */ });
```

`ProviderInstallRules` compiles common dialects:

- `FomodInstallRule`: claims `fomod/ModuleConfig.xml`; without answers returns `InstallChoiceGroup`s, with answers reads selected sources and preserves `PlanHash`; refuses missing selected source (`InvalidPlan`) and maps destination via provider-relative callback. FOMOD file dependencies use `LoaderInstallRequest.Inventory` (explicit `Missing`/`Inactive`/`Active` resolve; absent/`Unknown` warns and leaves unresolved, never guesses); Recipes builds inventory from current profile + observed tree.
- `ManualInstallRule`: maps literal archive prefixes to profile-relative target prefixes, skips directories/root docs, refuses unsafe targets, returns `null` when nothing matches.

A plan with choices and no files requests explicit answers. `recipe mods plan` returns rows, files, `RuleId`, `ModType`, `Installer`, `PlanHash` and choice groups without writing. Answers are semicolon-separated `group=value` (`rl recipe mods install pack Author/Mod --choices "variant=b" --allow-network --allow-write`) persisted as `installChoices` (schema 2) with rule/type/hash; export/share/update/reinstall replay each package's own answers. These are metadata, not paths or a pack rule language.

## Profile schema 2

```json
{
  "schemaVersion": 2,
  "name": "default",
  "loadOrder": ["Author/First", "Author/Second"],
  "packages": [{
    "namespace": "Author", "name": "First", "version": "1.0.0", "enabled": true,
    "installRule": "example.standard", "modType": "example.mod", "installChoices": ["variant=b"],
    "installPlanHash": "9f2c...", "priority": 0,
    "files": [{ "path": "BepInEx/plugins/Example/shared.dll", "sha256": "9f2c...",
                "shadowPath": ".rook/shadow/Author-Second/BepInEx/plugins/Example/shared.dll" }]
  }]
}
```

Schema 1 normalizes in memory; other schemas refused. `loadOrder` is empty or complete over enabled packages; `SetLoadOrder` refuses disabled/duplicate/omitted-enabled entries; toggling/removing reconciles order without stale keys.

Contested target paths: while an owner is enabled, exactly one record is materialized winner with empty `shadowPath`; others keep bytes at deterministic `.rook/shadow/<Namespace-Name>/<target>` (never linked). Winner = `priority` descending, then effective load order later-wins (declaration order fallback). `ContentProfiles` materializes the winner on every profile write, captures displaced winners to their shadow, leaves targets in place when all owners disabled, and never deletes user-edited targets. Export carries `priority` + `shadowPath`; share carries `priority` but re-downloads package bytes.

Use `recipe mods order PACK` to inspect deployment order and `--order "A,B" --allow-write --yes` to set it. Place required dependencies before their dependents. Auto-sort does this deterministically and refuses cycles. The same rules apply to `IContentEdit` in the desktop.

When a loader supports explicit order, its activation writer receives the complete sequence and returns `ProfileFileWrite` entries in the same journaled write as `profile.json`. Otherwise the order still settles file conflicts, not plugin startup order. For example, BepInEx resolves plugin dependencies itself.

## Adding a loader

1. Create `modules/Re.Module.<Loader>` with `[assembly: LauncherModuleContract(ModuleContract.Version)]` and `minHostApi` matching the current contract.
2. Reference `Re.GameFamilies.Loaders` (and `Re.Module.Sdk`); the base launcher does not reference family libraries.
3. Implement `ILoaderFamilyProvider`; register via `builder.Services.Provide(LoaderFamilyRegistry.FromProviders(...))` or merge into an existing registry.
4. Add a pack whose `family`, `loader.primitive`, `profile.primitive` and `requires.primitives` match the descriptor; pack remains data-only (archive pin, allowlist, roots, profile shape values, launch mode).
5. Add provider tests: rule selection, choice-required then answered plan, unsafe path refusal, profile shape, activation file.

No Recipes change is required. A pack whose provider module is absent stays visible with a diagnostic; effects are refused until registered.

## Current limits

- Pack schema stays data-only; providers compile rules; packs cannot carry rule/script/regex/glob/arbitrary destinations.
- `recipe mods plan` exposes `InstallChoiceGroup`s; desktop Add Mod renders them and calls `recipe mods install --choices`; other surfaces still need to answer and replay groups.
- Profiles materialize one winner per contested path with per-package shadows; deletion only removes bytes the store placed; load order settles ties, not a per-file override language.
- Mod types are metadata; deployment remains family profile layout; future engine may route by `ModType`.
- Family libraries are module-owned projects. Third-party providers reference the contract project or local feed; no published family-contract NuGet package yet, so this line is not a stable third-party ABI.

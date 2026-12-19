using System.IO.Compression;
using System.Text;
using Re.Abi;
using Re.Accounts;
using Re.Application.Doctor;
using Re.Application.Operations;
using Re.GameFamilies.Loaders;
using Re.Module.Sdk;
using Re.Product;
using Re.Product.Sharing;

namespace Re.Module.Loaders.Tests;

/// <summary>Compiled descriptors and install rules for the non-BepInEx loader families. The
/// fixtures are synthetic archives: no loader version, hash, URL or game pack is claimed.</summary>
public sealed class ExtendedLoaderProviderTests
{
    [Fact]
    public void FirstParty_registry_contains_the_old_and_extended_primitives()
    {
        var registry = FirstPartyLoaderFamilies.CreateRegistry("test");

        Assert.Equal(
            new[]
            {
                "bepinex5.loader",
                "bepinex6.loader",
                "melonloader.loader",
                "melonloader.classic",
                "umm.loader",
                "northstar.loader",
                "gdweave.loader",
                "shimloader.loader",
            },
            registry.All.Select(family => family.Primitive).ToArray());
        Assert.Empty(registry.Rejections);
    }

    [Fact]
    public void Module_registration_merges_into_an_existing_registry()
    {
        var services = new ModuleServices();
        var existing = LoaderFamilyRegistry.FromProviders(
            "existing",
            new BepInEx5LoaderProvider(),
            new MelonLoaderProvider());
        services.Provide(existing);

        new LoadersModule().Configure(new TestModuleBuilder(services));

        Assert.Same(existing, services.Find<LoaderFamilyRegistry>());
        Assert.NotNull(existing.Find("bepinex5.loader"));
        Assert.NotNull(existing.Find("melonloader.loader"));
        Assert.NotNull(existing.Find("melonloader.classic"));
        Assert.NotNull(existing.Find("umm.loader"));
        Assert.NotNull(existing.Find("northstar.loader"));
        Assert.NotNull(existing.Find("gdweave.loader"));
        Assert.NotNull(existing.Find("shimloader.loader"));
    }

    [Fact]
    public void A_second_provider_module_does_not_replace_the_registry()
    {
        var services = new ModuleServices();
        var first = LoaderFamilyComposition.Register(
            services,
            "first",
            new BepInEx5LoaderProvider(),
            new BepInEx6LoaderProvider(),
            new MelonLoaderProvider());
        var second = LoaderFamilyComposition.Register(
            services,
            "second",
            new ClassicMelonLoaderProvider(),
            new UnityModManagerProvider(),
            new NorthstarProvider(),
            new GDWeaveProvider(),
            new ShimloaderProvider());

        Assert.Same(first, second);
        Assert.Same(first, services.Find<LoaderFamilyRegistry>());
        foreach (var primitive in new[]
                 {
                     "bepinex5.loader",
                     "bepinex6.loader",
                     "melonloader.loader",
                     "melonloader.classic",
                     "umm.loader",
                     "northstar.loader",
                     "gdweave.loader",
                     "shimloader.loader",
                 })
        {
            Assert.NotNull(second.Find(primitive));
        }
    }

    [Fact]
    public void Classic_melonloader_maps_the_explicit_mods_and_userdata_tree()
    {
        var plan = Plan(
            new ClassicMelonLoaderProvider(),
            Zip(
                ("Mods/CoolMod/CoolMod.dll", "assembly"),
                ("mods/CoolMod/config.json", "{}"),
                ("UserData/CoolMod/settings.cfg", "settings"),
                ("README.md", "docs")),
            ClassicMelonLoaderProvider.Variant);

        Assert.Equal("melonloader.classic-archive", plan.RuleId);
        Assert.Equal(
            new[]
            {
                "Mods/CoolMod/CoolMod.dll",
                "Mods/CoolMod/config.json",
                "UserData/CoolMod/settings.cfg",
            },
            plan.Files.Select(file => file.Path).ToArray());
    }

    [Fact]
    public void UnityModManager_maps_mods_and_a_root_dll_to_its_package_directory()
    {
        var plan = Plan(
            new UnityModManagerProvider(),
            Zip(
                ("Mods/CoolMod/Info.json", "{}"),
                ("Mods/CoolMod/CoolMod.dll", "assembly"),
                ("RootMod.dll", "root"),
                ("README.md", "docs")),
            variant: string.Empty);

        Assert.Equal("umm.archive", plan.RuleId);
        Assert.Equal(
            new[]
            {
                "Mods/Author-CoolMod/RootMod.dll",
                "Mods/CoolMod/CoolMod.dll",
                "Mods/CoolMod/Info.json",
            },
            plan.Files.Select(file => file.Path).ToArray());
    }

    [Fact]
    public void Northstar_maps_mods_and_plugins_under_its_content_root()
    {
        var plan = Plan(
            new NorthstarProvider(),
            Zip(
                ("mods/CoolMod/mod.json", "{}"),
                ("plugins/Native.dll", "plugin")),
            variant: string.Empty);

        Assert.Equal("northstar.archive", plan.RuleId);
        Assert.Equal(
            new[]
            {
                "Northstar/R2Northstar/mods/CoolMod/mod.json",
                "Northstar/R2Northstar/plugins/Native.dll",
            },
            plan.Files.Select(file => file.Path).ToArray());
    }

    [Fact]
    public void GDWeave_maps_mods_under_its_content_root()
    {
        var plan = Plan(
            new GDWeaveProvider(),
            Zip(("mods/CoolMod/manifest.json", "{}")),
            variant: string.Empty);

        Assert.Equal("gdweave.archive", plan.RuleId);
        Assert.Equal(
            new[] { "GDWeave/mods/CoolMod/manifest.json" },
            plan.Files.Select(file => file.Path).ToArray());
    }

    [Fact]
    public void Shimloader_maps_mods_under_its_content_root()
    {
        var plan = Plan(
            new ShimloaderProvider(),
            Zip(("mods/CoolMod/mod.json", "{}")),
            variant: string.Empty);

        Assert.Equal("shimloader.archive", plan.RuleId);
        Assert.Equal(
            new[] { "Mods/CoolMod/mod.json" },
            plan.Files.Select(file => file.Path).ToArray());
    }

    [Fact]
    public void Classic_melonloader_refuses_another_profile_variant()
    {
        var provider = new ClassicMelonLoaderProvider();

        var error = Assert.Throws<InvalidOperationException>(() =>
            Plan(provider, Zip(("Mods/CoolMod/CoolMod.dll", "assembly")), "recursive"));

        Assert.Contains("classic", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_case_colliding_destination_is_refused()
    {
        var provider = new ClassicMelonLoaderProvider();

        var error = Assert.Throws<InvalidDataException>(() =>
            Plan(
                provider,
                Zip(
                    ("Mods/Cool/Mod.dll", "one"),
                    ("mods/cool/Mod.dll", "two")),
                ClassicMelonLoaderProvider.Variant));

        Assert.Contains("differs only by case", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(
        "melonloader.classic",
        "melonloader-classic/v1",
        "melonloader.classic-profile",
        "classic",
        "MelonLoader/Dependencies/Bootstrap.dll",
        "MelonLoader")]
    [InlineData(
        "umm.loader",
        "umm/v1",
        "umm.content-profile",
        null,
        "UMM/Core/UnityModManager.dll",
        "UMM")]
    [InlineData(
        "northstar.loader",
        "northstar/v1",
        "northstar.content-profile",
        null,
        "Northstar/R2Northstar/Northstar.dll",
        "Northstar")]
    [InlineData(
        "gdweave.loader",
        "gdweave/v1",
        "gdweave.content-profile",
        null,
        "GDWeave/core/GDWeave.dll",
        "GDWeave")]
    [InlineData(
        "shimloader.loader",
        "shimloader/v1",
        "shimloader.content-profile",
        null,
        "UE4SS/UE4SS.dll",
        "UE4SS")]
    public void Descriptors_declare_their_loader_facts(
        string primitive,
        string family,
        string profile,
        string? variant,
        string preloader,
        string root)
    {
        var descriptor = FirstPartyLoaderFamilies.CreateRegistry().Require(primitive);

        Assert.Equal(family, descriptor.Family);
        Assert.Equal(profile, descriptor.ProfilePrimitive);
        Assert.Equal(variant, descriptor.ProfileVariant);
        Assert.Equal(preloader, descriptor.Preloader);
        Assert.Contains(root, descriptor.BaseRoots);
        Assert.NotEmpty(descriptor.InstallRules);
    }

    private static LoaderInstallPlan Plan(
        ILoaderFamilyProvider provider,
        byte[] zip,
        string variant) =>
        provider.Families.Single().PlanInstall(
            zip,
            "Author",
            "CoolMod",
            "1.0.0",
            variant,
            choices: null,
            warnings: new List<string>());

    private static byte[] Zip(params (string Path, string Text)[] files)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, text) in files)
            {
                var entry = zip.CreateEntry(path);
                using var output = entry.Open();
                var bytes = Encoding.UTF8.GetBytes(text);
                output.Write(bytes);
            }
        }
        return stream.ToArray();
    }

    private sealed class TestModuleBuilder(ModuleServices services) : IModuleConfiguration
    {
        public ModuleServices Services { get; } = services;

        public void AddGame(IGameStatus game)
        {
        }

        public void AddAccountProvider(IAccountProvider provider)
        {
        }

        public void AddShareGame(IShareGame game)
        {
        }

        public void AddContentSortProvider(IContentSortProvider provider)
        {
        }

        public void AddPlugin(PluginId id, IPlugin plugin)
        {
        }

        public void AddDoctorProbe(IDoctorProbe probe)
        {
        }

        public void AddDaemonHandler(
            string kind,
            Func<DaemonRequest, CancellationToken, Task<SubmitResolution>> handler)
        {
        }
    }
}

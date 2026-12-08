namespace Re.GameFamilies.Loaders.Tests;

public sealed class BepInExPackageMapperTests
{
    [Fact]
    public void Map_applies_the_bepinex_layout_rules()
    {
        var zip = TestArchives.Zip(
            ("BepInEx/plugins/thing/Mod.dll", "mod"),
            ("plugins/Other.dll", "other"),
            ("patchers/Patcher.dll", "patcher"),
            ("BepInEx/monomod/MonoMod.dll", "monomod"),
            ("config/settings.cfg", "config"),
            ("bare.dll", "bare"),
            ("README.md", "readme"),
            ("BepInEx/core/BepInEx.Preloader.dll", "core"));
        var warnings = new List<string>();

        var files = BepInExPackageMapper.Map(zip, "acme", "widget", warnings);

        Assert.Equal(
            new[]
            {
                "BepInEx/config/settings.cfg",
                "BepInEx/monomod/MonoMod.dll",
                "BepInEx/patchers/Patcher.dll",
                "BepInEx/plugins/acme-widget/Other.dll",
                "BepInEx/plugins/acme-widget/bare.dll",
                "BepInEx/plugins/acme-widget/thing/Mod.dll",
            },
            files.Select(file => file.Path).ToArray());
        Assert.DoesNotContain(files, file => file.Path.Contains("Preloader", StringComparison.Ordinal));
        Assert.DoesNotContain(warnings, warning =>
            warning.Contains("README", StringComparison.Ordinal));
        Assert.Contains(warnings, warning =>
            warning.Contains("BepInEx/core/BepInEx.Preloader.dll", StringComparison.Ordinal));
    }

    [Fact]
    public void Map_refuses_a_case_only_destination_collision()
    {
        var zip = TestArchives.Zip(("bare.dll", "one"), ("BARE.DLL", "two"));

        Assert.Throws<InvalidDataException>(() =>
            BepInExPackageMapper.Map(zip, "acme", "widget", new List<string>()));
    }

    [Fact]
    public void Map_refuses_an_unsafe_package_directory()
    {
        var zip = TestArchives.Zip(("bare.dll", "bare"));

        Assert.Throws<ArgumentException>(() =>
            BepInExPackageMapper.Map(zip, "acme", "../widget", new List<string>()));
    }

    [Fact]
    public void Map_skips_unknown_layouts_with_a_warning()
    {
        var zip = TestArchives.Zip(("docs/notes.txt", "notes"), ("data.bin", "data"));
        var warnings = new List<string>();

        var files = BepInExPackageMapper.Map(zip, "acme", "widget", warnings);

        Assert.Empty(files);
        Assert.Equal(2, warnings.Count);
    }
}

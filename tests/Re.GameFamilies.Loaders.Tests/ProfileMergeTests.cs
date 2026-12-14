using System.Text;
using Re.GameKit;

namespace Re.GameFamilies.Loaders.Tests;

public sealed class ProfileMergeTests
{
    private const string Root = "Northstar/R2Northstar";
    private const string BuiltIn = "Northstar/R2Northstar/mods/Northstar.Custom/mod.json";

    [Fact]
    public void Activate_copies_only_profile_files_and_keeps_loader_built_ins()
    {
        using var temp = new Fixture();
        var relative = "Northstar/R2Northstar/mods/CoolMod/main.dll";
        WriteProfileFile(temp, relative, "cool");
        temp.Save(relative, "cool");

        temp.Profiles.Activate("default", adopt: false);

        Assert.Equal("default", temp.Profiles.ActiveName);
        var manifestPath = Path.Combine(
            temp.Layout.ProfileRoot("default"), ".rook", "merge.json");
        Assert.True(File.Exists(manifestPath));
        var manifest = File.ReadAllText(manifestPath);
        Assert.True(manifest.Contains(relative, StringComparison.Ordinal), manifest);
        Assert.Equal("cool", File.ReadAllText(temp.GamePath(relative)));
        Assert.Equal("built-in", File.ReadAllText(temp.GamePath(BuiltIn)));
    }

    [Fact]
    public void Disable_removes_only_the_profile_copy_and_restores_it_on_enable()
    {
        using var temp = new Fixture();
        var relative = "Northstar/R2Northstar/mods/CoolMod/main.dll";
        WriteProfileFile(temp, relative, "cool");
        temp.Save(relative, "cool");
        temp.Profiles.Activate("default", adopt: false);

        temp.Profiles.SetEnabled(["acme/cool"], enabled: false, force: false);

        Assert.False(File.Exists(temp.GamePath(relative)));
        Assert.Equal("built-in", File.ReadAllText(temp.GamePath(BuiltIn)));

        temp.Profiles.SetEnabled(["acme/cool"], enabled: true, force: false);

        Assert.Equal("cool", File.ReadAllText(temp.GamePath(relative)));
    }

    [Fact]
    public void Switching_profiles_removes_the_previous_copy()
    {
        using var temp = new Fixture();
        var first = "Northstar/R2Northstar/mods/CoolMod/main.dll";
        WriteProfileFile(temp, first, "cool");
        temp.Save(first, "cool");
        temp.Profiles.Activate("default", adopt: false);

        temp.Profiles.Create("other");
        temp.WriteOtherProfile();
        temp.Profiles.Activate("other", adopt: false);

        Assert.False(File.Exists(temp.GamePath(first)));
        Assert.Equal(
            "other",
            File.ReadAllText(temp.GamePath("Northstar/R2Northstar/mods/OtherMod/main.dll")));
        Assert.Equal("built-in", File.ReadAllText(temp.GamePath(BuiltIn)));
    }

    [Fact]
    public void A_user_edited_copy_is_never_deleted()
    {
        using var temp = new Fixture();
        var relative = "Northstar/R2Northstar/mods/CoolMod/main.dll";
        WriteProfileFile(temp, relative, "cool");
        temp.Save(relative, "cool");
        temp.Profiles.Activate("default", adopt: false);
        File.WriteAllText(temp.GamePath(relative), "edited");

        temp.Profiles.SetEnabled(["acme/cool"], enabled: false, force: false);

        Assert.Equal("edited", File.ReadAllText(temp.GamePath(relative)));
    }

    [Fact]
    public void A_package_cannot_replace_a_loader_built_in()
    {
        using var temp = new Fixture();
        WriteProfileFile(temp, BuiltIn, "evil");
        temp.Save(BuiltIn, "evil");

        Assert.Throws<InvalidOperationException>(() =>
            temp.Profiles.Activate("default", adopt: false));

        Assert.Equal("built-in", File.ReadAllText(temp.GamePath(BuiltIn)));
    }

    [Fact]
    public void A_conflicting_activation_keeps_the_previous_marker_and_game_files()
    {
        using var temp = new Fixture();
        var cool = "Northstar/R2Northstar/mods/CoolMod/main.dll";
        WriteProfileFile(temp, cool, "cool");
        temp.Save(cool, "cool");
        temp.Profiles.Activate("default", adopt: false);

        temp.Profiles.Create("bad");
        var badFile = Path.Combine(
            temp.Layout.ProfileRoot("bad"), BuiltIn);
        Directory.CreateDirectory(Path.GetDirectoryName(badFile)!);
        File.WriteAllText(badFile, "evil");
        var evilBytes = Encoding.UTF8.GetBytes("evil");
        temp.Profiles.Save(new ProfileDocument(
        [
            new InstalledPackage(
                "acme",
                "evil",
                "1.0.0",
                [],
                true,
                [new ManagedFile(BuiltIn, AtomicFile.Sha256(evilBytes))]),
        ])
        {
            Name = "bad",
        });

        var error = Assert.Throws<InvalidOperationException>(() =>
            temp.Profiles.Activate("bad", adopt: false));

        Assert.Contains("installed loader", error.Message, StringComparison.Ordinal);
        Assert.Equal("default", temp.Profiles.ActiveName);
        Assert.Equal("cool", File.ReadAllText(temp.GamePath(cool)));
        Assert.Equal("built-in", File.ReadAllText(temp.GamePath(BuiltIn)));
    }

    [Fact]
    public void Saving_an_active_profile_that_conflicts_keeps_the_document_and_game()
    {
        using var temp = new Fixture();
        var cool = "Northstar/R2Northstar/mods/CoolMod/main.dll";
        WriteProfileFile(temp, cool, "cool");
        temp.Save(cool, "cool");
        temp.Profiles.Activate("default", adopt: false);
        var builtInProfilePath = Path.Combine(
            temp.Layout.ProfileRoot("default"), BuiltIn);
        Directory.CreateDirectory(Path.GetDirectoryName(builtInProfilePath)!);
        File.WriteAllText(builtInProfilePath, "evil");
        var evilBytes = Encoding.UTF8.GetBytes("evil");

        Assert.Throws<InvalidOperationException>(() =>
            temp.Profiles.Save(new ProfileDocument(
            [
                new InstalledPackage(
                    "acme",
                    "cool",
                    "1.0.0",
                    [],
                    true,
                    [new ManagedFile(cool, AtomicFile.Sha256(Encoding.UTF8.GetBytes("cool")))]),
                new InstalledPackage(
                    "acme",
                    "evil",
                    "1.0.0",
                    [],
                    true,
                    [new ManagedFile(BuiltIn, AtomicFile.Sha256(evilBytes))]),
            ])
            {
                Name = "default",
            }));

        var document = temp.Profiles.Read("default");
        Assert.Single(document.Packages);
        Assert.Equal("acme/cool", document.Packages[0].Key);
        Assert.Equal("cool", File.ReadAllText(temp.GamePath(cool)));
        Assert.Equal("built-in", File.ReadAllText(temp.GamePath(BuiltIn)));
    }

    private static void WriteProfileFile(Fixture fixture, string relative, string text)
    {
        var path = Path.Combine(fixture.Layout.ProfileRoot("default"), relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly TempDirectory _temp = new();

        internal Fixture()
        {
            var root = _temp.Combine("launcher");
            var game = _temp.Combine("game");
            Directory.CreateDirectory(Path.Combine(game, "Northstar/R2Northstar/mods/Northstar.Custom"));
            File.WriteAllText(Path.Combine(game, BuiltIn), "built-in");
            Layout = new LoaderLayout(root, game);
            Profiles = new ContentProfiles(
                Layout,
                new ContentProfileOptions
                {
                    ContentRoot = Root,
                    ContentDirectories = ["mods", "plugins"],
                    MergeContent = true,
                    IsLoaderOwnedFile = path =>
                        string.Equals(path, BuiltIn, StringComparison.Ordinal),
                },
                new DirectProfileWriter(Layout));
            Profiles.Create("default");
        }

        internal LoaderLayout Layout { get; }

        internal ContentProfiles Profiles { get; }

        internal string GamePath(string relative) =>
            Path.Combine(Layout.GameDirectory!, relative);

        internal void Save(string relative, string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            Profiles.Save(new ProfileDocument(
            [
                new InstalledPackage(
                    "acme",
                    "cool",
                    "1.0.0",
                    [],
                    true,
                    [new ManagedFile(relative, AtomicFile.Sha256(bytes))]),
            ])
            {
                Name = "default",
            });
        }

        internal void WriteOtherProfile()
        {
            const string relative = "Northstar/R2Northstar/mods/OtherMod/main.dll";
            var path = Path.Combine(Layout.ProfileRoot("other"), relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "other");
            Profiles.Save(new ProfileDocument(
            [
                new InstalledPackage(
                    "acme",
                    "other",
                    "1.0.0",
                    [],
                    true,
                    [new ManagedFile(relative, AtomicFile.Sha256(Encoding.UTF8.GetBytes("other")))]),
            ])
            {
                Name = "other",
            });
        }

        public void Dispose() => _temp.Dispose();
    }
}

using System.Text;

namespace Re.GameFamilies.Loaders.Tests;

public sealed class ProfileOrderTests
{
    [Fact]
    public void Schema_one_is_read_as_schema_two_without_an_explicit_order()
    {
        using var temp = new TempDirectory();
        var layout = new LoaderLayout(temp.Combine("launcher"), temp.Combine("game"));
        Directory.CreateDirectory(layout.ProfileRoot("default"));
        File.WriteAllText(
            layout.ProfileFile("default"),
            """
            {
              "schemaVersion": 1,
              "name": "default",
              "packages": [
                {
                  "namespace": "acme",
                  "name": "widget",
                  "version": "1.0.0",
                  "dependencies": [],
                  "enabled": true,
                  "files": []
                }
              ]
            }
            """);
        var profiles = Build(layout);

        var document = profiles.Read("default");

        Assert.Equal(2, document.SchemaVersion);
        Assert.Empty(document.LoadOrder);
        Assert.Equal("acme/widget", Assert.Single(document.Packages).Key);
    }

    [Fact]
    public void An_unknown_profile_schema_is_refused()
    {
        using var temp = new TempDirectory();
        var layout = new LoaderLayout(temp.Combine("launcher"), temp.Combine("game"));
        Directory.CreateDirectory(layout.ProfileRoot("default"));
        File.WriteAllText(layout.ProfileFile("default"), """{ "schemaVersion": 3, "packages": [] }""");
        var profiles = Build(layout);

        Assert.Throws<InvalidDataException>(() => profiles.Read("default"));
    }

    [Fact]
    public void Load_order_must_name_every_enabled_package_once()
    {
        using var temp = new TempDirectory();
        var layout = new LoaderLayout(temp.Combine("launcher"), temp.Combine("game"));
        var profiles = Build(layout);
        profiles.Create("default");
        profiles.Save(new ProfileDocument(
        [
            Package("acme", "first"),
            Package("acme", "second"),
        ])
        {
            Name = "default",
        });

        Assert.Throws<InvalidOperationException>(() => profiles.SetLoadOrder(["acme/first"]));
        Assert.Throws<InvalidOperationException>(() =>
            profiles.SetLoadOrder(["acme/first", "acme/first"]));
        var order = profiles.SetLoadOrder(["acme/second", "acme/first"]);

        Assert.Equal(["acme/second", "acme/first"], order);
        Assert.Equal(["acme/second", "acme/first"], profiles.Read("default").LoadOrder);
        Assert.Equal(
            "acme/second\nacme/first",
            File.ReadAllText(Path.Combine(layout.ProfileRoot("default"), "order.txt")));
    }

    [Fact]
    public void Disabling_a_package_reconciles_the_explicit_order_and_the_activation_file()
    {
        using var temp = new TempDirectory();
        var layout = new LoaderLayout(temp.Combine("launcher"), temp.Combine("game"));
        var profiles = Build(layout);
        profiles.Create("default");
        profiles.Save(new ProfileDocument(
        [
            Package("acme", "first"),
            Package("acme", "second"),
        ])
        {
            Name = "default",
            LoadOrder = ["acme/second", "acme/first"],
        });
        Assert.Equal(
            "acme/second\nacme/first",
            File.ReadAllText(Path.Combine(layout.ProfileRoot("default"), "order.txt")));

        profiles.SetEnabled(["acme/second"], enabled: false, force: false);

        var document = profiles.Read("default");
        Assert.Equal(["acme/first"], document.LoadOrder);
        Assert.Equal(
            "acme/first",
            File.ReadAllText(Path.Combine(layout.ProfileRoot("default"), "order.txt")));
    }

    [Fact]
    public async Task A_direct_journaled_apply_normalizes_a_stale_load_order()
    {
        using var temp = new TempDirectory();
        var layout = new LoaderLayout(temp.Combine("launcher"), temp.Combine("game"));
        var profiles = Build(layout);
        profiles.Create("default");
        profiles.Save(new ProfileDocument(
        [
            Package("acme", "first"),
            Package("acme", "second"),
        ])
        {
            Name = "default",
            LoadOrder = ["acme/first", "acme/second"],
        });
        var stale = new ProfileDocument([Package("acme", "first")])
        {
            Name = "default",
            LoadOrder = ["acme/first", "acme/second"],
        };

        await profiles.ApplyAsync(
            new ProfileChange(
                "default",
                [new ProfileFileWrite(
                    "profiles/default/profile.json",
                    System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(stale))],
                []),
            CancellationToken.None);

        var document = profiles.Read("default");
        Assert.Equal(["acme/first"], document.LoadOrder);
        Assert.Equal(
            "acme/first",
            File.ReadAllText(Path.Combine(layout.ProfileRoot("default"), "order.txt")));
    }

    [Fact]
    public void Activation_rewrites_the_family_order_file_from_the_profile()
    {
        using var temp = new TempDirectory();
        var game = temp.Combine("game");
        Directory.CreateDirectory(game);
        var layout = new LoaderLayout(temp.Combine("launcher"), game);
        var profiles = Build(layout);
        profiles.Create("default");
        profiles.Save(new ProfileDocument([Package("acme", "first")])
        {
            Name = "default",
            LoadOrder = ["acme/first"],
        });
        File.WriteAllText(Path.Combine(layout.ProfileRoot("default"), "order.txt"), "stale");

        profiles.Activate("default", adopt: false);

        Assert.Equal(
            "acme/first",
            File.ReadAllText(Path.Combine(layout.ProfileRoot("default"), "order.txt")));
    }

    private static InstalledPackage Package(string ns, string name) =>
        new(ns, name, "1.0.0", [], true, []);

    private static ContentProfiles Build(LoaderLayout layout)
    {
        var options = new ContentProfileOptions
        {
            ContentRoot = string.Empty,
            ContentDirectories = ["Mods"],
            ActivationWrites = document => document.LoadOrder.Count == 0
                ? []
                : [
                    new ProfileFileWrite(
                        $"profiles/{document.Name}/order.txt",
                        Encoding.UTF8.GetBytes(string.Join('\n', document.LoadOrder))),
                ],
        };
        return new ContentProfiles(
            layout,
            options,
            new DirectProfileWriter(layout),
            new FakeProfileLinker());
    }
}

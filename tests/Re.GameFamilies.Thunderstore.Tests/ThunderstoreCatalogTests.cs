using Re.GameFamilies.Content;

namespace Re.GameFamilies.Thunderstore.Tests;

public sealed class ThunderstoreCatalogTests
{
    private static readonly PackageSourceDescriptor Descriptor = new(
        "thunderstore",
        "thunderstore.source",
        "thunderstore-ecosystem",
        "Thunderstore",
        "Package metadata and verified archives",
        "https://thunderstore.io",
        "thunderstore-catalog",
        []);

    private const string Valid = """
    {
      "schema": 1,
      "kind": "thunderstore-catalog",
      "source": "thunderstore-ecosystem",
      "revision": "2026-12-08",
      "schemaVersion": "0.3.0",
      "games": [
        {
          "id": "valheim",
          "displayName": "Valheim",
          "community": "valheim",
          "support": "curated",
          "reason": null,
          "steamAppId": 892970,
          "loader": "bepinex",
          "executables": ["valheim.exe", "valheim.x86_64"],
          "dataFolder": "valheim_Data",
          "packId": "valheim"
        },
        {
          "id": "brotato",
          "displayName": "Brotato",
          "community": "brotato",
          "support": "catalog",
          "reason": "loader",
          "steamAppId": 1942280,
          "loader": "godotml",
          "executables": ["Brotato.exe"],
          "dataFolder": null,
          "packId": null
        }
      ]
    }
    """;

    [Fact]
    public void ParsesAValidCatalogAndFindsById()
    {
        var catalog = PackageGameCatalog.Parse(Valid, Descriptor);

        Assert.Empty(catalog.Errors);
        Assert.Equal(2, catalog.Games.Count);
        Assert.Equal(
            PackageCatalogGame.SupportCurated,
            catalog.Find("valheim")!.Support);
        Assert.Equal(
            PackageCatalogGame.ReasonLoader,
            catalog.Find("brotato")!.Reason);
    }

    [Fact]
    public void ParsesTheSameDocumentFromUtf8BytesWithIdenticalDiagnostics()
    {
        var fromText = PackageGameCatalog.Parse(Valid, Descriptor);
        var fromBytes = PackageGameCatalog.Parse(
            System.Text.Encoding.UTF8.GetBytes(Valid), Descriptor);

        Assert.Empty(fromBytes.Errors);
        Assert.Equal(fromText.Errors, fromBytes.Errors);
        Assert.Equal(
            fromText.Games.Select(game => game.Id),
            fromBytes.Games.Select(game => game.Id));
        Assert.Equal(
            fromText.Games.Select(game => game.Support),
            fromBytes.Games.Select(game => game.Support));

        var invalid = Valid.Replace(
            "\"support\": \"catalog\",",
            "\"support\": \"nonsense\",",
            StringComparison.Ordinal);
        var badText = PackageGameCatalog.Parse(invalid, Descriptor);
        var badBytes = PackageGameCatalog.Parse(
            System.Text.Encoding.UTF8.GetBytes(invalid), Descriptor);
        Assert.Equal(badText.Errors, badBytes.Errors);
        Assert.Equal(
            badText.Games.Select(game => game.Id),
            badBytes.Games.Select(game => game.Id));
    }

    [Fact]
    public void RefusesAnUnknownField()
    {
        var json = Valid.Replace(
            "\"schemaVersion\": \"0.3.0\",",
            "\"schemaVersion\": \"0.3.0\", \"unexpected\": true,",
            StringComparison.Ordinal);

        var catalog = PackageGameCatalog.Parse(json, Descriptor);

        Assert.Contains(catalog.Errors, error => error.Contains("unexpected"));
        Assert.Empty(catalog.Games);
    }

    [Fact]
    public void DropsOneInvalidEntryWithoutHidingTheOthers()
    {
        var json = Valid.Replace(
            "\"support\": \"catalog\",",
            "\"support\": \"nonsense\",",
            StringComparison.Ordinal);

        var catalog = PackageGameCatalog.Parse(json, Descriptor);

        Assert.Contains(catalog.Errors, error => error.Contains("brotato"));
        Assert.Single(catalog.Games, game => game.Id == "valheim");
    }

    [Fact]
    public void RefusesACatalogOnlyEntryThatNamesAPack()
    {
        var json = Valid.Replace(
            "\"packId\": null",
            "\"packId\": \"brotato\"",
            StringComparison.Ordinal);

        var catalog = PackageGameCatalog.Parse(json, Descriptor);

        Assert.Contains(catalog.Errors, error => error.Contains("brotato"));
        Assert.Single(catalog.Games, game => game.Id == "valheim");
    }

    [Fact]
    public void EmptyCarriesItsDiagnostics()
    {
        var catalog = PackageGameCatalog.Empty("missing catalog");

        Assert.Empty(catalog.Games);
        Assert.Equal(["missing catalog"], catalog.Errors);
    }
}

using FluentAssertions;
using Re.Steam;
using Re.Vocab.Core;

namespace Re.Module.Library.Tests;

public sealed class LibrarySteamArtworkTests
{
    [Fact]
    public void LogoOnlyLeavesTheCardImageNull()
    {
        var resolved = LibrarySteamArtwork.From(
            [new SteamArtwork("/steam/logo.png", SteamArtworkKind.Logo)]);

        resolved.Should().NotBeNull();
        resolved!.Image.Should().BeNull();
        resolved.Branding!.Logo!.Source.Should().Be("/steam/logo.png");
        resolved.Branding.Logo.Role.Should().Be(ImageRole.Emblem);
        resolved.Branding.Backdrop.Should().BeNull();
    }

    [Fact]
    public void RealCoverOutranksASquareIconAndCarriesLogoAndHero()
    {
        var resolved = LibrarySteamArtwork.From(
        [
            new SteamArtwork("/steam/logo.png", SteamArtworkKind.Logo),
            new SteamArtwork("/steam/library_600x900.jpg", SteamArtworkKind.Capsule),
            new SteamArtwork("/steam/library_hero.jpg", SteamArtworkKind.Hero),
            new SteamArtwork("/steam/icon.jpg", SteamArtworkKind.Icon),
        ]);

        resolved!.Image!.Source.Should().Be("/steam/library_600x900.jpg");
        resolved.Image.Role.Should().Be(ImageRole.Emblem);
        resolved.Branding!.Logo!.Source.Should().Be("/steam/logo.png");
        resolved.Branding.Backdrop!.Source.Should().Be("/steam/library_hero.jpg");
    }

    [Fact]
    public void SquareIconIsTheLastResortAndKeepsTheIconRole()
    {
        var resolved = LibrarySteamArtwork.From(
            [new SteamArtwork("/steam/icon.jpg", SteamArtworkKind.Icon)]);

        resolved!.Image!.Source.Should().Be("/steam/icon.jpg");
        resolved.Image.Role.Should().Be(ImageRole.Icon);
        resolved.Branding.Should().BeNull();
    }
}

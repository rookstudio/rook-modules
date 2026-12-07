namespace Re.GameFamilies.Thunderstore.Tests;

public sealed class ThunderstorePackageSpecTests
{
    [Theory]
    [InlineData("Owner/Pkg", "Owner", "Pkg", null)]
    [InlineData("Owner/Pkg@1.2.3", "Owner", "Pkg", "1.2.3")]
    [InlineData("Owner-Pkg", "Owner", "Pkg", null)]
    [InlineData("Owner-Pkg-1.2.3", "Owner", "Pkg", "1.2.3")]
    [InlineData("Owner-Some-Name-1.0.0", "Owner", "Some-Name", "1.0.0")]
    [InlineData(" owner___x.1/pk_g.2 ", "owner___x.1", "pk_g.2", null)]
    public void ParsesSupportedSpellings(
        string text,
        string @namespace,
        string name,
        string? version)
    {
        var spec = ThunderstorePackageSpec.Parse(text);

        Assert.Equal(@namespace, spec.Namespace);
        Assert.Equal(name, spec.Name);
        Assert.Equal(version, spec.Version);
        Assert.Equal($"{@namespace}/{name}", spec.Key);
        Assert.Equal($"{@namespace}-{name}", spec.FullName);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("NoSeparator")]
    [InlineData("A/B/C")]
    [InlineData("A/B@")]
    [InlineData("A/B@1..0")]
    [InlineData("A/B@1.0.")]
    [InlineData("../Owner/Pkg")]
    [InlineData("/Owner/Pkg")]
    [InlineData("Owner\\Pkg")]
    public void RejectsUnsupportedSpellings(string? text)
    {
        Assert.False(ThunderstorePackageSpec.TryParse(text, out _));
        Assert.Throws<FormatException>(() => ThunderstorePackageSpec.Parse(text));
    }
}

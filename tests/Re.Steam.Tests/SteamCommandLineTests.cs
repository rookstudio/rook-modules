using FluentAssertions;

namespace Re.Steam.Tests;

public sealed class SteamCommandLineTests
{
    [Fact]
    public void SplitsQuotedArgumentsWithoutLosingBackslashes()
    {
        SteamCommandLine.Split("--foo \"two words\" 'three words' C:\\Games\\foo.exe")
            .Should().Equal("--foo", "two words", "three words", @"C:\Games\foo.exe");
    }

    [Fact]
    public void EmptyInputYieldsNoArguments()
    {
        SteamCommandLine.Split(null).Should().BeEmpty();
        SteamCommandLine.Split("   ").Should().BeEmpty();
    }
}

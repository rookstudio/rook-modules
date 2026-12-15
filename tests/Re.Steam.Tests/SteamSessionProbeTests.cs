using FluentAssertions;

namespace Re.Steam.Tests;

public sealed class SteamSessionProbeTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "re-steam-session-tests", Guid.NewGuid().ToString("n"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
                TestDirectory.Delete(_root);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void TheMostRecentRememberedLoginIsReportedAsLocalEvidence()
    {
        WriteLoginUsers(
            """
            "users"
            {
                "76561198000000001"
                {
                    "AccountName" "older"
                    "PersonaName" "Older Player"
                    "RememberPassword" "1"
                    "Timestamp" "1700000000"
                }
                "76561198000000002"
                {
                    "AccountName" "newer"
                    "PersonaName" "Newer Player"
                    "RememberPassword" "1"
                    "Timestamp" "1795703946"
                }
            }
            """);

        var state = SteamSessionProbe.Inspect(_root);

        state.Known.Should().BeTrue();
        state.AccountId.Should().Be("76561198000000002");
        state.AccountName.Should().Be("newer");
        state.PersonaName.Should().Be("Newer Player");
        state.LastLogin.Should().Be(DateTimeOffset.FromUnixTimeSeconds(1795703946));
        state.Detail.Should().Contain("Last Steam login: Newer Player (newer)");
        state.Detail.Should().Contain("ownership remain unverified");
    }

    [Fact]
    public void TheProductProbeDoesNotReadAccountIdentity()
    {
        WriteLoginUsers(
            """
            "users"
            {
                "76561198000000002"
                {
                    "AccountName" "newer"
                    "PersonaName" "Newer Player"
                    "Timestamp" "1795703946"
                }
            }
            """);

        var state = SteamSessionProbe.InspectWithoutIdentity(_root);

        state.Known.Should().BeTrue();
        state.AccountId.Should().BeNull();
        state.AccountName.Should().BeNull();
        state.PersonaName.Should().BeNull();
        state.LastLogin.Should().BeNull();
        state.Detail.Should().Contain("identity is not read");
    }

    [Fact]
    public void TheEnvironmentSessionUsesTheIdentityFreeProbe()
    {
        Directory.CreateDirectory(Path.Combine(_root, "steamapps"));
        WriteLoginUsers(
            """
            "users"
            {
                "76561198000000002"
                {
                    "AccountName" "newer"
                    "PersonaName" "Newer Player"
                    "Timestamp" "1795703946"
                }
            }
            """);
        var environment = SteamEnvironment.Discover(
            [], new SteamDiscoveryOptions(Root: _root, Home: _root));

        environment.Should().NotBeNull();
        var state = environment!.Session;

        state.Known.Should().BeTrue();
        state.AccountName.Should().BeNull();
        state.PersonaName.Should().BeNull();
        state.Detail.Should().Contain("identity is not read");
    }

    [Fact]
    public void MissingLoginUsersIsUnknownNotAnError()
    {
        Directory.CreateDirectory(_root);

        var state = SteamSessionProbe.Inspect(_root);

        state.Known.Should().BeFalse();
        state.Detail.Should().Contain("no remembered-login file");
    }

    [Fact]
    public void MalformedLoginUsersIsUnknown()
    {
        Directory.CreateDirectory(Path.Combine(_root, "config"));
        File.WriteAllText(Path.Combine(_root, "config", "loginusers.vdf"), "\"users\" {");

        var state = SteamSessionProbe.Inspect(_root);

        state.Known.Should().BeFalse();
        state.Detail.Should().Contain("unreadable");
    }

    [Fact]
    public void NoRememberedUsersIsUnknown()
    {
        WriteLoginUsers("\"users\" { }");

        var state = SteamSessionProbe.Inspect(_root);

        state.Known.Should().BeFalse();
        state.AccountId.Should().BeNull();
    }

    private void WriteLoginUsers(string body)
    {
        Directory.CreateDirectory(Path.Combine(_root, "config"));
        File.WriteAllText(Path.Combine(_root, "config", "loginusers.vdf"), body);
    }
}

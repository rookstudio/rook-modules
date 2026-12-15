using FluentAssertions;
using Re.Abi;
using Re.Accounts;
using Re.Module.Accounts;
using Re.Module.Sdk;
using Re.Module.Testing;
using Re.Product;

namespace Re.Module.Accounts.Tests;

/// <summary>Account login must be an interactive, long-running operation. Starting a provider
/// flow on a headless surface would reach the network and then fail at the missing prompt.</summary>
public sealed class AccountModuleTests
{
    [Fact]
    public async Task LoginIsDeclaredLongRunning()
    {
        await using var host = await AccountHost.StartAsync(interactive: true);

        host.Commands.Single(command => command.Route == "re.accounts/account.login")
            .Declaration.Execution.Should().Be(CommandExecution.LongRunning);
        host.Commands.Single(command =>
                command.Route == "re.accounts/account.login-capability")
            .Declaration.Execution.Should().Be(CommandExecution.LongRunning);
    }

    [Fact]
    public async Task CapabilityLoginUsesTheInteractiveProviderAdvertisingThatCapability()
    {
        var provider = new FakeAccountProvider();
        await using var host = await AccountHost.StartAsync(interactive: true, provider);

        var run = await host.RunAsync(
            "--json", "account", "login-capability", "game:session");

        run.Succeeded.Should().BeTrue(run.StandardOutput + run.StandardError);
        provider.LoginCalls.Should().Be(1);
        (await host.Services.Require<AccountRepository>().ListAsync())
            .Should().ContainSingle(account => account.Provider == "fake");
    }

    [Fact]
    public async Task UnknownCapabilityFailsWithoutCallingAProvider()
    {
        var provider = new FakeAccountProvider();
        await using var host = await AccountHost.StartAsync(interactive: true, provider);

        var run = await host.RunAsync(
            "--json", "account", "login-capability", "missing-capability");

        run.Succeeded.Should().BeFalse();
        (run.StandardOutput + run.StandardError).Should().Contain("account.provider-unavailable");
        provider.LoginCalls.Should().Be(0);
    }

    [Fact]
    public async Task HeadlessCapabilityLoginRefusesBeforeTheProviderIsCalled()
    {
        var provider = new FakeAccountProvider();
        await using var host = await AccountHost.StartAsync(interactive: false, provider);

        var run = await host.RunAsync(
            "--json", "account", "login-capability", "game:session");

        run.Succeeded.Should().BeFalse();
        (run.StandardOutput + run.StandardError).Should().Contain("account.interactive-required");
        provider.LoginCalls.Should().Be(0);
    }

    [Fact]
    public async Task AccountListPayloadCarriesInstalledOnlineProvidersOnly()
    {
        var provider = new FakeAccountProvider();
        await using var host = await AccountHost.StartAsync(interactive: true, provider);
        await host.Services.Require<AccountRepository>().SaveAsync(new Account
        {
            Id = "fake:seeded",
            Provider = "fake",
            Username = "Seeded User",
            CredentialHandle = "handle",
        });

        var run = await host.RunAsync("--json", "account", "list");

        run.Succeeded.Should().BeTrue(run.StandardOutput + run.StandardError);
        using var document = System.Text.Json.JsonDocument.Parse(run.StandardOutput.Trim());
        var providers = document.RootElement
            .GetProperty("data")
            .GetProperty("payload")
            .GetProperty("providers")
            .EnumerateArray()
            .ToArray();
        providers.Should().ContainSingle();
        providers[0].GetProperty("id").GetString().Should().Be("fake");
        providers[0].GetProperty("displayName").GetString().Should().Be("Fake");
    }

    [Fact]
    public async Task HeadlessProviderLoginRefusesBeforeTheProviderIsCalled()
    {
        var provider = new FakeAccountProvider();
        await using var host = await AccountHost.StartAsync(interactive: false, provider);

        var run = await host.RunAsync("--json", "account", "login", "fake");

        run.Succeeded.Should().BeFalse();
        (run.StandardOutput + run.StandardError).Should().Contain("account.interactive-required");
        provider.LoginCalls.Should().Be(0);
    }

    [Fact]
    public async Task OfflineLoginStillWorksWithoutAPrompt()
    {
        await using var host = await AccountHost.StartAsync(interactive: false);

        var run = await host.RunAsync("--json", "account", "login", "offline", "--name", "Steve");

        run.Succeeded.Should().BeTrue(run.StandardOutput + run.StandardError);
        (await host.Services.Require<AccountRepository>().GetAsync("offline:steve"))
            .Should().NotBeNull();
    }

    [Fact]
    public async Task BrowserChallengeRendersWithoutADeviceCode()
    {
        var provider = new FakeAccountProvider
        {
            OnLoginRequest = async (request, ct) =>
            {
                await request.PresentChallenge(
                    AccountChallenge.Browser("https://example.test/authorize"), ct);
                return new AccountLoginResult(
                    new AccountDraft("fake:browser", "Browser User", "fake-profile"),
                    new AccountCredential { AccessToken = "access", RefreshToken = "refresh" });
            },
        };
        await using var host = await AccountHost.StartAsync(interactive: true, provider);

        var run = await host.RunAsync("--json", "account", "login", "fake");

        run.Succeeded.Should().BeTrue(run.StandardOutput + run.StandardError);
        var prompt = ((TestPrompt)host.Host.Prompt).Calls;
        var shown = prompt.Should().ContainSingle(call => call.Kind == "show").Subject;
        shown.Options.Should().Contain(line => line.Contains(
            "https://example.test/authorize", StringComparison.Ordinal));
        shown.Options.Should().NotContain(line => line.Contains(
            "Enter code", StringComparison.Ordinal));
    }

    [Fact]
    public void ProviderManifestsDeclareOnlyConsumingRoots()
    {
        var root = ManifestRoot();
        string[] Roots(string module) =>
            System.Text.Json.JsonDocument.Parse(
                    File.ReadAllText(Path.Combine(root, "modules", module, "module.json")))
                .RootElement.GetProperty("contributes")
                .GetProperty("commandRoots")
                .EnumerateArray()
                .Select(item => item.GetString()!)
                .ToArray();

        Roots("Re.Module.Accounts.ElyBy").Should().BeEquivalentTo("library", "minecraft", "party");
        Roots("Re.Module.Accounts.Microsoft").Should()
            .BeEquivalentTo("library", "minecraft", "party", "sunrise");
    }

    private static string ManifestRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory);
             directory is not null;
             directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(
                    directory.FullName, "modules", "Re.Module.Accounts.ElyBy", "module.json")))
            {
                return directory.FullName;
            }
        }
        throw new DirectoryNotFoundException(
            "Could not find the rook-modules checkout above " + AppContext.BaseDirectory);
    }

    [Fact]
    public async Task ProviderTimeoutBecomesAFailurePayloadInsteadOfAnInterrupt()
    {
        var provider = new FakeAccountProvider
        {
            OnLogin = _ => Task.FromException<AccountLoginResult>(
                new TaskCanceledException("provider timeout", new TimeoutException())),
        };
        await using var host = await AccountHost.StartAsync(interactive: true, provider);

        var run = await host.RunAsync("--json", "account", "login", "fake");

        run.Succeeded.Should().BeFalse();
        (run.StandardOutput + run.StandardError).Should().Contain("account.timeout");
        provider.LoginCalls.Should().Be(1);
    }
}

internal sealed class AccountHost : IAsyncDisposable
{
    private AccountHost(ModuleTestHost host, FakeAccountProvider provider)
    {
        Host = host;
        Provider = provider;
    }

    public ModuleTestHost Host { get; }

    public FakeAccountProvider Provider { get; }

    public IReadOnlyList<ModuleCommand> Commands => Host.Commands;

    public ModuleServices Services => Host.Services;

    public static async Task<AccountHost> StartAsync(
        bool interactive,
        FakeAccountProvider? provider = null)
    {
        provider ??= new FakeAccountProvider();
        var accounts = new TestAccounts();
        accounts.Providers.Register(provider);
        var services = new ModuleServices();
        services.Provide<IStore>(accounts.Store);
        accounts.ProvideTo(services);

        var prompt = new TestPrompt { IsInteractive = interactive };
        var host = await ModuleTestHost.StartAsync(
            new AccountsModule(),
            new ModuleTestHostOptions
            {
                Services = services,
                Prompt = prompt,
                MachineReadable = true,
            });
        return new AccountHost(host, provider);
    }

    public Task<ModuleRun> RunAsync(params string[] args) => Host.RunAsync(args);

    public ValueTask DisposeAsync() => Host.DisposeAsync();
}

internal sealed class FakeAccountProvider : IAccountProvider
{
    public string Id => "fake";

    public string DisplayName => "Fake";

    public IReadOnlyCollection<string> Capabilities => ["game:session"];

    public int LoginCalls { get; private set; }

    public Func<CancellationToken, Task<AccountLoginResult>>? OnLogin { get; init; }

    public Func<AccountLoginRequest, CancellationToken, Task<AccountLoginResult>>?
        OnLoginRequest { get; init; }

    public Func<Account, AccountCredential, CancellationToken, Task<AccountLoginResult>>?
        OnRefresh { get; init; }

    public Task<AccountLoginResult> LoginAsync(
        AccountLoginRequest request,
        CancellationToken ct = default)
    {
        LoginCalls++;
        return OnLoginRequest?.Invoke(request, ct)
            ?? OnLogin?.Invoke(ct)
            ?? Task.FromResult(Result());
    }

    public Task<AccountLoginResult> RefreshAsync(
        Account account,
        AccountCredential current,
        CancellationToken ct = default) =>
        OnRefresh?.Invoke(account, current, ct) ?? Task.FromResult(Result());

    private static AccountLoginResult Result() =>
        new(
            new AccountDraft("fake:one", "Fake User", "fake-profile"),
            new AccountCredential { AccessToken = "access", RefreshToken = "refresh" });
}

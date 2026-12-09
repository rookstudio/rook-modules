using FluentAssertions;
using Re.Abi;
using Re.Accounts;
using Re.Testing;

namespace Re.Module.Accounts.Tests;

public sealed class AccountMaterialTests
{
    [Fact]
    public async Task AcquireMaterialStoresNamedValuesAndDisposesTheLease()
    {
        var vault = new TrackingVault();
        var repository = new AccountRepository(new InMemoryStore());
        var providers = new AccountProviderRegistry();
        var provider = new SessionProvider();
        providers.Register(provider);
        var service = new AccountService(repository, providers, () => vault);
        var account = await SeedAsync(
            repository, vault, expiry: new DateTimeOffset(2031, 1, 1, 0, 0, 0, TimeSpan.Zero));

        var lease = await service.AcquireMaterialAsync(account, SessionProvider.Capability);

        lease.Materials.Select(material => material.Name)
            .Should().Equal("identity-token", "session-token");
        lease.Materials.Select(material => material.Provider.Value)
            .Should().OnlyContain(id => id == "fake");
        lease.ExpiresUtc.Should().Be(new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero));

        var values = new List<string>();
        foreach (var material in lease.Materials)
        {
            values.Add(await material.Source.UseAsync(
                material.Reference, value => Task.FromResult(value)));
        }
        values.Should().Equal("identity-value", "session-value");

        var uses = vault.Uses;
        var foreign = new SecretRef(account.CredentialHandle!);
        var foreignUse = () => lease.Materials[0].Source.UseAsync(
            foreign, value => Task.FromResult(value));
        await foreignUse.Should().ThrowAsync<InvalidOperationException>(
            "the session vault cannot read the account's durable credential");
        vault.Uses.Should().Be(uses);

        await lease.DisposeAsync();

        vault.Count.Should().Be(1, "the account credential itself is not leased material");
        vault.Deletes.Should().Be(2);
        foreach (var material in lease.Materials)
        {
            var use = () => material.Source.UseAsync(
                material.Reference, value => Task.FromResult(value));
            await use.Should().ThrowAsync<ObjectDisposedException>(
                "a lease cannot be read after it is disposed");
        }
    }

    [Fact]
    public async Task MaterialUsesTheRefreshedAccessTokenAndEarliestExpiry()
    {
        var vault = new TrackingVault();
        var repository = new AccountRepository(new InMemoryStore());
        var providers = new AccountProviderRegistry();
        var provider = new SessionProvider
        {
            SessionExpiry = new DateTimeOffset(2029, 1, 1, 0, 0, 0, TimeSpan.Zero),
        };
        providers.Register(provider);
        var service = new AccountService(repository, providers, () => vault);
        var account = await SeedAsync(
            repository,
            vault,
            expiry: DateTimeOffset.UtcNow.AddMinutes(-5),
            refreshToken: "old-refresh");

        var lease = await service.AcquireMaterialAsync(account, SessionProvider.Capability);

        provider.LastAccessToken.Should().Be("refreshed-access");
        lease.ExpiresUtc.Should().Be(provider.SessionExpiry);
        await lease.DisposeAsync();
    }

    [Fact]
    public async Task ProviderWithoutTheSessionSeamIsRefused()
    {
        var vault = new TrackingVault();
        var repository = new AccountRepository(new InMemoryStore());
        var providers = new AccountProviderRegistry();
        providers.Register(new PlainProvider());
        var service = new AccountService(repository, providers, () => vault);
        var account = await SeedAsync(repository, vault, expiry: DateTimeOffset.UtcNow.AddHours(1));

        var acquire = () => service.AcquireMaterialAsync(account, PlainProvider.Capability);

        var refusal = await acquire.Should().ThrowAsync<AccountProviderException>();
        refusal.Which.Code.Should().Be("capability-unavailable");
        vault.Count.Should().Be(1);
    }

    [Fact]
    public async Task DuplicateMaterialNamesAreRefusedBeforeStorage()
    {
        var vault = new TrackingVault();
        var repository = new AccountRepository(new InMemoryStore());
        var providers = new AccountProviderRegistry();
        providers.Register(new SessionProvider
        {
            Result = new AccountSessionResult(
                [
                    new AccountSessionValue("same", "one"),
                    new AccountSessionValue("same", "two"),
                ]),
        });
        var service = new AccountService(repository, providers, () => vault);
        var account = await SeedAsync(repository, vault, expiry: DateTimeOffset.UtcNow.AddHours(1));

        var acquire = () => service.AcquireMaterialAsync(account, SessionProvider.Capability);

        var refusal = await acquire.Should().ThrowAsync<AccountProviderException>();
        refusal.Which.Code.Should().Be("session-incomplete");
        vault.Count.Should().Be(1, "only the seeded account credential was stored");
    }

    private static async Task<Account> SeedAsync(
        AccountRepository repository,
        TrackingVault vault,
        DateTimeOffset expiry,
        string refreshToken = "refresh")
    {
        var handle = await vault.StoreAsync(AccountCredentialCodec.Serialize(
            new AccountCredential
            {
                AccessToken = "access",
                RefreshToken = refreshToken,
            }));
        var account = new Account
        {
            Id = "fake:one",
            Provider = "fake",
            Username = "Fake User",
            ProfileId = "profile",
            ExpiryUtc = expiry,
            CredentialHandle = handle.Value,
        };
        await repository.SaveAsync(account);
        return account;
    }

    private sealed class SessionProvider : IAccountProvider, IAccountSessionProvider
    {
        public const string Capability = "fake:session";

        public string Id => "fake";
        public string DisplayName => "Fake";
        public IReadOnlyCollection<string> Capabilities => [Capability];
        public AccountSessionResult Result { get; init; } = new(
            [
                new AccountSessionValue("identity-token", "identity-value"),
                new AccountSessionValue("session-token", "session-value"),
            ],
            new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero));
        public DateTimeOffset? SessionExpiry { get; init; } =
            new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public string? LastAccessToken { get; private set; }

        public Task<AccountLoginResult> LoginAsync(
            AccountLoginRequest request,
            CancellationToken ct = default) => throw new NotSupportedException();

        public Task<AccountLoginResult> RefreshAsync(
            Account account,
            AccountCredential current,
            CancellationToken ct = default) =>
            Task.FromResult(new AccountLoginResult(
                new AccountDraft("fake:one", "Fake User", "profile"),
                new AccountCredential
                {
                    AccessToken = "refreshed-access",
                    RefreshToken = "refreshed-refresh",
                }));

        public Task<AccountSessionResult> CreateSessionAsync(
            Account account,
            string accessToken,
            AccountSessionRequest request,
            CancellationToken ct = default)
        {
            LastAccessToken = accessToken;
            return Task.FromResult(Result with { ExpiryUtc = SessionExpiry });
        }
    }

    private sealed class PlainProvider : IAccountProvider
    {
        public const string Capability = "fake:session";
        public string Id => "fake";
        public string DisplayName => "Fake";
        public IReadOnlyCollection<string> Capabilities => [Capability];

        public Task<AccountLoginResult> LoginAsync(
            AccountLoginRequest request,
            CancellationToken ct = default) => throw new NotSupportedException();

        public Task<AccountLoginResult> RefreshAsync(
            Account account,
            AccountCredential current,
            CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class TrackingVault : ISecretVault
    {
        private readonly Dictionary<SecretRef, string> _values = [];

        public int Count
        {
            get
            {
                lock (_values)
                    return _values.Count;
            }
        }

        public int Deletes { get; private set; }

        public int Uses { get; private set; }

        public Task<SecretRef> StoreAsync(string value, CancellationToken ct = default)
        {
            var reference = new SecretRef(Guid.NewGuid().ToString("N"));
            lock (_values)
                _values[reference] = value;
            return Task.FromResult(reference);
        }

        public Task<T> UseAsync<T>(
            SecretRef reference,
            Func<string, Task<T>> use,
            CancellationToken ct = default)
        {
            lock (_values)
            {
                if (!_values.TryGetValue(reference, out var value))
                    throw new KeyNotFoundException();
                Uses++;
                return use(value);
            }
        }

        public Task DeleteAsync(SecretRef reference, CancellationToken ct = default)
        {
            lock (_values)
            {
                _values.Remove(reference);
                Deletes++;
            }
            return Task.CompletedTask;
        }
    }
}

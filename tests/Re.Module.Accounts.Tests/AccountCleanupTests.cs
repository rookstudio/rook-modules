using FluentAssertions;
using Re.Abi;
using Re.Accounts;

namespace Re.Module.Accounts.Tests;

public sealed class AccountCleanupTests
{
    [Fact]
    public async Task AFailedOldCredentialDeleteIsRetriedOnTheNextRefresh()
    {
        var store = new Re.Testing.InMemoryStore();
        var accounts = new AccountRepository(store);
        var providers = new AccountProviderRegistry();
        providers.Register(new FakeAccountProvider
        {
            OnRefresh = (_, _, _) => Task.FromResult(
                new AccountLoginResult(
                    new AccountDraft("fake:one", "Fake User", "profile"),
                    new AccountCredential { AccessToken = "new", RefreshToken = "new-refresh" })),
        });
        var vault = new FlakyVault();
        var service = new AccountService(accounts, providers, () => vault);
        var handle = await vault.StoreAsync(
            AccountCredentialCodec.Serialize(new AccountCredential
            {
                AccessToken = "old",
                RefreshToken = "old-refresh",
            }));
        var account = new Account
        {
            Id = "fake:one",
            Provider = "fake",
            Username = "Fake User",
            ProfileId = "profile",
            CredentialHandle = handle.Value,
        };
        await accounts.SaveAsync(account);

        var first = await service.RefreshAsync(account);
        first.OldCredentialCleanupPending.Should().BeTrue();
        vault.Contains(handle).Should().BeTrue("the failed delete is retained for retry");

        var second = await service.RefreshAsync((await accounts.GetAsync(account.Id))!);
        second.OldCredentialCleanupPending.Should().BeFalse();
        vault.Contains(handle).Should().BeFalse();
    }

    [Fact]
    public async Task LogoutRemovesMetadataWhenTheCredentialIsAlreadyGone()
    {
        var store = new Re.Testing.InMemoryStore();
        var accounts = new AccountRepository(store);
        var vault = new MissingSecretVault();
        var service = new AccountService(
            accounts,
            new AccountProviderRegistry(),
            () => vault);
        var account = new Account
        {
            Id = "fake:gone",
            Provider = "fake",
            Username = "Gone",
            ProfileId = "profile",
            CredentialHandle = "missing",
        };
        await accounts.SaveAsync(account);

        await service.LogoutAsync(account.Id);

        (await accounts.GetAsync(account.Id)).Should().BeNull(
            "a keyring reset must not make the account row undeletable");
    }

    private sealed class MissingSecretVault : ISecretVault
    {
        public Task<SecretRef> StoreAsync(string value, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<T> UseAsync<T>(
            SecretRef reference,
            Func<string, Task<T>> use,
            CancellationToken ct = default) =>
            throw new KeyNotFoundException("secret is gone");

        public Task DeleteAsync(SecretRef reference, CancellationToken ct = default) =>
            throw new KeyNotFoundException("secret is gone");
    }

    private sealed class FlakyVault : ISecretVault
    {
        private readonly Dictionary<SecretRef, string> _secrets = [];
        private bool _failedOnce;

        public Task<SecretRef> StoreAsync(string value, CancellationToken ct = default)
        {
            var reference = new SecretRef(Guid.NewGuid().ToString("N"));
            _secrets[reference] = value;
            return Task.FromResult(reference);
        }

        public Task<T> UseAsync<T>(
            SecretRef reference,
            Func<string, Task<T>> use,
            CancellationToken ct = default) =>
            use(_secrets[reference]);

        public Task DeleteAsync(SecretRef reference, CancellationToken ct = default)
        {
            if (!_failedOnce)
            {
                _failedOnce = true;
                throw new IOException("simulated vault delete failure");
            }

            _secrets.Remove(reference);
            return Task.CompletedTask;
        }

        public bool Contains(SecretRef reference) => _secrets.ContainsKey(reference);
    }
}

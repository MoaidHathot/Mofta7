using System.Net;
using System.Text;
using System.Text.Json;
using Azure.Core;
using Azure.Identity;
using Microsoft.Identity.Client;
using Mofta7.Entra;
using Mofta7.OAuth;

namespace Mofta7.Tests;

public class AuthenticationTests
{
    [Theory]
    [InlineData("http://example.test/")]
    [InlineData("https://user@example.test/")]
    [InlineData("https://example.test/?x=1")]
    [InlineData("https://example.test/#fragment")]
    public void RequiresFixedHttpsResource(string endpoint) =>
        Assert.Throws<ArgumentException>(() => new TokenTarget("test", new(endpoint), []));

    [Fact]
    public async Task CacheOptInSingleFlightExpiryEvictionAndPartitioning()
    {
        var provider = new TestIdentity();
        var uncached = new TokenSource(provider);
        Assert.NotSame(await uncached.GetTokenAsync(), await uncached.GetTokenAsync());
        var cache = new MemoryTokenCache();
        var source = new TokenSource(provider, cache, clock: provider.Clock);
        provider.DuringAcquire = async ct => await Task.Yield();
        var tokens = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => source.GetTokenAsync().AsTask()));
        Assert.All(tokens, token => Assert.Same(tokens[0], token));
        Assert.Equal(3, provider.Acquisitions);
        Assert.DoesNotContain("synthetic", JsonSerializer.Serialize(tokens));
        Assert.DoesNotContain("synthetic", tokens[0].ToString());
        provider.Clock.Advance(TimeSpan.FromMinutes(3));
        var refreshed = await source.GetTokenAsync();
        Assert.NotSame(tokens[0], refreshed);
        await source.EvictAsync("p1");
        Assert.NotSame(refreshed, await source.GetTokenAsync());
        provider.Current = new("p2");
        Assert.Equal("p2", (await source.GetTokenAsync()).AccountId);
        var different = new TestIdentity { Partition = "different" };
        _ = await new TokenSource(different, cache).GetTokenAsync();
        Assert.Equal(1, different.Acquisitions);
    }

    [Fact]
    public async Task LateAccountChangeAndExpiredCredentialFailClosed()
    {
        var provider = new TestIdentity();
        var source = new TokenSource(provider, new MemoryTokenCache());
        provider.DuringAcquire = _ => { provider.Current = new("other"); return Task.CompletedTask; };
        var failure = await Assert.ThrowsAsync<Mofta7Exception>(() => source.GetTokenForAsync("p1").AsTask());
        Assert.Equal(AuthError.AccountChanged, failure.Error);
        provider.Current = new("p1");
        provider.DuringAcquire = null;
        provider.Lifetime = TimeSpan.FromMinutes(-1);
        failure = await Assert.ThrowsAsync<Mofta7Exception>(() => source.GetTokenAsync().AsTask());
        Assert.Equal(AuthError.InvalidToken, failure.Error);
    }

    [Fact]
    public async Task ProviderRejectionCanOnlyBeResolvedByExplicitSignIn()
    {
        var provider = new TestIdentity { Current = null };
        var source = new TokenSource(provider);
        Assert.Equal(AuthError.InteractionRequired, (await Assert.ThrowsAsync<Mofta7Exception>(() => source.GetTokenAsync().AsTask())).Error);
        Assert.Equal(0, provider.Interactions);
        await source.SignInAsync();
        var azure = new BoundTokenCredential(source);
        await Assert.ThrowsAsync<Mofta7Exception>(() => azure.GetTokenAsync(new(["write"]), default).AsTask());
        Assert.Equal(0, provider.Acquisitions);
        Assert.Equal("synthetic-1", (await azure.GetTokenAsync(new(["read"]), default)).Token);
        var pinned = new BoundTokenCredential(source, provider.Current!.Id);
        provider.Current = new("another-account");
        var switched = await Assert.ThrowsAsync<Mofta7Exception>(() => pinned.GetTokenAsync(new(["read"]), default).AsTask());
        Assert.Equal(AuthError.AccountChanged, switched.Error);
        Assert.Equal(1, provider.Acquisitions);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => source.GetTokenAsync(new(true)).AsTask());
    }

    [Fact]
    public async Task EntraPersistsOnlyAccountMetadataByOptInAndRestoresSilently()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var target = new TestIdentity().Target;
            var options = new EntraOptions(Guid.NewGuid(), Guid.NewGuid(), "test") { ProtectedCacheDirectory = dir.FullName };
            var sdk = new FakeAzure(options);
            var settings = new List<InteractiveBrowserCredentialOptions>();
            TokenSource Open(EntraOptions config) => new(new EntraProvider(target, config, o => { settings.Add(o); return sdk; }));
            var first = Open(options);
            Assert.Null(await first.GetAccountAsync());
            Assert.Empty(settings);
            var signedIn = await first.SignInAsync();
            var file = Assert.Single(dir.GetFiles());
            Assert.DoesNotContain("synthetic", await File.ReadAllTextAsync(file.FullName));
            Assert.Equal(signedIn, await Open(options).GetAccountAsync());
            Assert.Equal("synthetic", (await Open(options).GetTokenAsync()).Reveal());
            Assert.Equal(1, sdk.Interactions);
            Assert.All(settings, s =>
            {
                Assert.True(s.DisableAutomaticAuthentication);
                Assert.False(s.TokenCachePersistenceOptions.UnsafeAllowUnencryptedStorage);
            });
            Assert.NotNull(settings.Last().AuthenticationRecord);
            Assert.Null(await Open(options with { Application = "other" }).GetAccountAsync());
            Assert.Null(await Open(options with { TenantId = Guid.NewGuid() }).GetAccountAsync());
            Assert.Null(await Open(options with { AuthorityHost = AzureAuthorityHosts.AzureGovernment }).GetAccountAsync());
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.SignInAsync(new(true)).AsTask());
            Assert.Equal(signedIn, await first.GetAccountAsync());
            await File.WriteAllTextAsync(file.FullName, "corrupt");
            Assert.Null(await first.GetAccountAsync());
            await File.WriteAllTextAsync(file.FullName, JsonSerializer.Serialize(new { tenantId = options.TenantId, clientId = options.ClientId }));
            Assert.Null(await first.GetAccountAsync());
            var memory = Open(options with { ProtectedCacheDirectory = null });
            await memory.SignInAsync();
            Assert.Null(settings.Last().TokenCachePersistenceOptions);
            Assert.Equal("synthetic", (await memory.GetTokenAsync()).Reveal());
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task ExistingCacheIdentityRestoresSelectionWithoutInteractionAndCanUseCustomStorage()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var target = new TestIdentity().Target;
            var store = new SelectionStore();
            var options = new EntraOptions(Guid.NewGuid(), Guid.NewGuid(), "client")
            {
                ProtectedCacheDirectory = dir.FullName,
                CacheNameFactory = identity => "host-" + Metadata.Fingerprint(identity.Target.Endpoint, identity.TenantId,
                    identity.ClientId, identity.RedirectUri, identity.Target.Scopes),
                AccountStore = store
            };
            var sdk = new FakeAzure(options);
            var name = "host-" + Metadata.Fingerprint(target.Endpoint, options.TenantId, options.ClientId, options.RedirectUri, target.Scopes);
            store.Selections[name] = IdentityModelFactory.AuthenticationRecord("fixture@example.test", "login.microsoftonline.com",
                "p1", options.TenantId.ToString(), options.ClientId.ToString());
            var provider = new EntraProvider(target, options, settings =>
            {
                Assert.Equal(name, settings.TokenCachePersistenceOptions.Name);
                Assert.False(settings.TokenCachePersistenceOptions.UnsafeAllowUnencryptedStorage);
                Assert.True(settings.DisableAutomaticAuthentication);
                return sdk;
            });
            var source = new TokenSource(provider);
            Assert.Equal("p1", provider.SelectedAccount()!.Id);
            Assert.Equal("p1", (await source.GetTokenAsync()).AccountId);
            Assert.Equal(0, sdk.Interactions);
            Assert.Null(new EntraProvider(target, options with { ClientId = Guid.NewGuid() }).SelectedAccount());
            Assert.Null(new EntraProvider(target, options with { TenantId = Guid.NewGuid(), CacheNameFactory = _ => name }).SelectedAccount());
            await source.SignInAsync();
            Assert.Equal(1, store.Writes);
            Assert.Single(store.Selections);
            Assert.Empty(dir.GetFiles());
            Assert.Throws<ArgumentException>(() => new EntraProvider(target, options with { CacheNameFactory = _ => "../other" }));
            Assert.Throws<ArgumentException>(() => new EntraProvider(target, options with { ProtectedCacheDirectory = null }));
        }
        finally { dir.Delete(true); }
    }

    private sealed class SelectionStore : IEntraAccountStore
    {
        public readonly Dictionary<string, AuthenticationRecord> Selections = [];
        public int Writes;
        public AuthenticationRecord? Read(string cacheName, CancellationToken ct) => Selections.GetValueOrDefault(cacheName);
        public ValueTask WriteAsync(string cacheName, AuthenticationRecord record, CancellationToken ct)
        {
            Writes++;
            Selections[cacheName] = record;
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public void ConditionalAccessCodeIsClassifiedWithoutErrorText()
    {
        var id = Guid.NewGuid();
        var error = new MsalServiceException("access_denied", "private")
        { CorrelationId = id.ToString(), ResponseBody = "{\"error_codes\":[53003]}" };
        var result = EntraProvider.Classify(new AuthenticationRequiredException("private", new(["read"]), error));
        Assert.Equal(AuthError.PolicyBlocked, result.Error);
        Assert.Equal(53003, result.ProviderCode);
        Assert.Equal(id, result.CorrelationId);
        Assert.DoesNotContain("private", result.ToString());
    }

    [Fact]
    public async Task OAuthUsesClientCredentialsAndRejectsInvalidTokenResponse()
    {
        int calls = 0;
        using var provider = new ClientCredentialsProvider(new TestIdentity().Target, new("https://id.test/token"), "app",
            _ => ValueTask.FromResult("fixture"), "tests", new Handler(async (r, ct) =>
            {
                calls++;
                Assert.Equal("id.test", r.RequestUri!.Host);
                var body = await r.Content!.ReadAsStringAsync(ct);
                Assert.Contains("grant_type=client_credentials", body);
                Assert.Contains("scope=read", body);
                var data = calls switch
                {
                    1 => """{"access_token":"synthetic","token_type":"Bearer","expires_in":3600}""",
                    2 => """{"access_token":"invalid","token_type":"DPoP"}""",
                    _ => """{"access_token":"wrongscope","token_type":"Bearer","expires_in":3600,"scope":"write"}"""
                };
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(data, Encoding.UTF8, "application/json") };
            }));
        var source = new TokenSource(provider);
        Assert.False(source.SupportsSignIn);
        Assert.Equal("synthetic", (await source.GetTokenAsync()).Reveal());
        await Assert.ThrowsAsync<Mofta7Exception>(() => source.GetTokenAsync().AsTask());
        await Assert.ThrowsAsync<Mofta7Exception>(() => source.GetTokenAsync().AsTask());
        Assert.Equal(3, calls);
    }

    private sealed class FakeAzure(EntraOptions options) : InteractiveBrowserCredential
    {
        public int Interactions;
        public override Task<AuthenticationRecord> AuthenticateAsync(TokenRequestContext context, CancellationToken ct)
        {
            Interactions++;
            using var stream = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new
            {
                version = "1.0",
                username = "fixture@example.test",
                authority = "https://login.microsoftonline.com/",
                homeAccountId = "p1",
                tenantId = options.TenantId,
                clientId = options.ClientId
            }));
            return Task.FromResult(AuthenticationRecord.Deserialize(stream, ct));
        }

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext context, CancellationToken ct) =>
            ValueTask.FromResult(new AccessToken("synthetic", DateTimeOffset.UtcNow.AddHours(1)));
    }
}

using Azure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Mofta7.Coordination;
using Mofta7.Entra;
using Mofta7.Inbox;
using Mofta7.Policies;
using Mofta7.Sqlite;

namespace Mofta7.Tests;

public class RegistrationTests
{
    [Fact]
    public async Task OptionalProviderExtensionsUseFinalBuilderDefaultsAndPerTargetOverrides()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var alternate = Path.Combine(root.FullName, "separate");
            var settings = new EntraOptions(Guid.NewGuid(), Guid.NewGuid(), "tests") { CacheNameFactory = _ => "fixture" };
            async Task Seed(string directory, string id) => await new FileEntraAccountStore(directory).WriteAsync("fixture",
                IdentityModelFactory.AuthenticationRecord("example@example.test", "login.microsoftonline.com", id,
                    settings.TenantId.ToString(), settings.ClientId.ToString()));
            await Seed(root.FullName, "default");
            await Seed(alternate, "override");
            TokenTarget Target(string name) => new(name, new Uri("https://example.test/api"), ["read"]);
            var services = new ServiceCollection();
            services.AddMofta7()
                .AddEntra(Target("one"), settings)
                .AddEntra(Target("two"), settings with { ProtectedCacheDirectory = alternate })
                .AddClientCredentials(Target("machine"), new("https://example.test/token"), "client",
                    _ => throw new InvalidOperationException("Selection must be local"), "tests")
                .UseProtectedTokenCache(root.FullName);
            await using var host = services.BuildServiceProvider();
            var client = host.GetRequiredService<Mofta7Client>();
            Assert.Equal("default", (await client.Tokens("one").GetAccountAsync())!.Id);
            Assert.Equal("override", (await client.Tokens("two").GetAccountAsync())!.Id);
            Assert.NotNull(await client.Tokens("machine").GetAccountAsync());
            Assert.Null(host.GetService<SqliteJournal>());
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task ExplicitStoresOverrideJournalAndAuditStillRequiresOptIn()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var services = new ServiceCollection();
            var grants = new MemoryApprovalStore();
            services.AddSingleton<IApprovalStore>(grants);
            services.AddSingleton<IApprovalReviewer>(CoordinationTests.Remember);
            services.AddMofta7().AddProvider(_ => new TestIdentity()).AddSqliteStore(root.FullName)
                .AddApprovals(new() { Remember = RememberPolicy.UntilRevoked }).AddInbox();
            await using var host = services.BuildServiceProvider();
            using var lease = await host.GetRequiredService<AccessCoordinator>().AuthorizeAsync(CoordinationTests.Read());
            Assert.Single(await grants.ListAsync(default));
            var journal = host.GetRequiredService<SqliteJournal>();
            Assert.Empty(await journal.ListAsync());
            Assert.Empty(await journal.ReadAsync());
            Assert.Empty(await host.GetRequiredService<InboxOperations>().HistoryAsync());
        }
        finally { root.Delete(true); }
    }
}

using Microsoft.Extensions.DependencyInjection;
using Mofta7;
using Mofta7.Coordination;
using Mofta7.Inbox;
using Mofta7.Policies;

var directory = Directory.CreateTempSubdirectory("mofta7-smoke-");
try
{
    var services = new ServiceCollection();
    services.AddMofta7()
        .AddProvider(_ => new LocalIdentity())
        .AddEntra(new("interactive", new("https://example.invalid/interactive"), ["read"]),
            new(Guid.NewGuid(), Guid.NewGuid(), "application"))
        .AddClientCredentials(new("machine", new("https://example.invalid/machine"), ["read"]),
            new("https://example.invalid/token"), "client", _ => throw new InvalidOperationException(), "application")
        .UseMemoryTokenCache()
        .AddApprovals(new() { Remember = RememberPolicy.For(TimeSpan.FromHours(4)) })
        .AddSqliteStore(directory.FullName)
        .AddAudit()
        .AddInbox();
    await using var provider = services.BuildServiceProvider();
    var ops = provider.GetRequiredService<InboxOperations>();
    var client = provider.GetRequiredService<Mofta7Client>();
    if (client.Names.Count() != 3 || await client.Tokens("interactive").GetAccountAsync() != null ||
        await client.Tokens("machine").GetAccountAsync() == null) throw new Exception("Provider registration failed");
    var access = client.Access("example");
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    var run = access.AuthorizeAsync(new("smoke", "first", "lookup", ["read"]), timeout.Token);
    if (!ops.Inbox.Decide(ops.Inbox.Pending.Single().Id, InboxDecision.Remember, "operator"))
        throw new Exception("No review response accepted");
    using var first = await run;
    using var second = await access.AuthorizeAsync(new("smoke", "second", "lookup", ["read"]), timeout.Token);
    await second.RequireAsync("read", timeout.Token);
    if (second.Permit?.Decision != ApprovalDecision.SavedGrant || (await ops.HistoryAsync()).Count == 0)
        throw new Exception("Rule or audit missing");
    if (!await ops.RevokeAsync((await ops.GrantsAsync()).Single().Id, "operator")) throw new Exception("Revocation failed");
    try { await first.RequireAsync("read"); throw new Exception("Retired grant accepted"); }
    catch (Mofta7Exception error) when (error.Error == AuthError.Revoked) { }
    Console.WriteLine("Package consumer passed: admission, saved grant, SQLite audit, revocation.");
}
finally { directory.Delete(true); }

sealed class LocalIdentity : IAuthenticationProvider
{
    public TokenTarget Target { get; } = new("example", new("https://example.invalid/mcp"), ["read"]);
    public string Partition => "package-test";
    public ValueTask<Account?> GetAccountAsync(CancellationToken ct) => ValueTask.FromResult<Account?>(new("fixture"));
    public ValueTask<BearerToken> AcquireSilentAsync(Account account, CancellationToken ct) =>
        ValueTask.FromResult(new BearerToken("synthetic", DateTimeOffset.UtcNow.AddMinutes(5), account.Id));
}

using Mofta7;

#if Core
using var handler = new Mofta7.Http.BearerHandler(new TokenSource(new Identity()));
#elif Sdk
var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
services.AddMofta7().AddApprovals().AddInbox().AddAudit();
using var inbox = new Mofta7.Inbox.AuthenticationInbox();
var access = new Mofta7.Coordination.AccessCoordinator(new(new Identity()), new(new(), inbox));
using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
var pending = access.AuthorizeAsync(new("test", "run", "preview", ["read"]), stop.Token);
if (!inbox.Decide(inbox.Pending.Single().Id, Mofta7.Inbox.InboxDecision.AllowOnce, "operator"))
    throw new InvalidOperationException("No pending review.");
using var lease = await pending;
await lease.RequireAsync("read");
#elif Entra
var identity = new Mofta7.Entra.EntraProvider(new Identity().Target, new(Guid.NewGuid(), Guid.NewGuid(), "standalone"));
if (identity.SelectedAccount() != null) throw new InvalidOperationException("Unexpected account");
using var handler = new Mofta7.Http.BearerHandler(new TokenSource(identity));
#elif OAuth
using var identity = new Mofta7.OAuth.ClientCredentialsProvider(new Identity().Target, new("https://example.invalid/token"),
    "client", _ => throw new InvalidOperationException(), "standalone");
using var handler = new Mofta7.Http.BearerHandler(new TokenSource(identity));
#elif Sqlite
using var db = new Mofta7.Sqlite.SqliteJournal(Path.Combine(AppContext.BaseDirectory, "journal"));
using var inbox = new Mofta7.Inbox.AuthenticationInbox(mode: db, audit: db);
if (inbox.AutoApprove) throw new InvalidOperationException("Unexpected automatic approval");
#elif Mcp
using var lease = await new Mofta7.Coordination.AccessCoordinator(new(new Identity()))
    .AuthorizeAsync(new("test", "run", "check", ["read"]));
await lease.RequireAsync("read");
_ = new Mofta7.Mcp.McpConnectionOptions();
#elif AspNetCore
var builder = Microsoft.AspNetCore.Builder.WebApplication.CreateBuilder();
builder.Services.AddMofta7().AddInbox();
await using var app = builder.Build();
Mofta7.AspNetCore.InboxEndpoints.MapMofta7Inbox(app, "operators", dashboard: true);
#else
#error Unknown package profile
#endif

sealed class Identity : IAuthenticationProvider
{
    public TokenTarget Target { get; } = new("test", new("https://example.invalid/resource"), ["read"]);
    public string Partition => "standalone";
    public ValueTask<Account?> GetAccountAsync(CancellationToken ct) => ValueTask.FromResult<Account?>(new("fixture"));
    public ValueTask<BearerToken> AcquireSilentAsync(Account account, CancellationToken ct) =>
        ValueTask.FromResult(new BearerToken("fixture", DateTimeOffset.UtcNow.AddMinutes(5), account.Id));
}

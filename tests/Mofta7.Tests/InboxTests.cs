using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Mofta7.AspNetCore;
using Mofta7.Coordination;
using Mofta7.Inbox;
using Mofta7.Policies;
using Mofta7.Sqlite;
using static Mofta7.Tests.CoordinationTests;

namespace Mofta7.Tests;

public class InboxTests
{
    [Fact]
    public async Task OneNotificationIndependentDecisionsAndOneRememberedGrant()
    {
        var identity = new TestIdentity();
        var notices = new NotificationChannel();
        using var inbox = new AuthenticationInbox(notifications: [notices]);
        var gate = new ApprovalGate(new() { Remember = RememberPolicy.UntilRevoked }, inbox);
        var service = new AccessCoordinator(new(identity), gate);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var calls = Enumerable.Range(1, 4).Select(i => service.AuthorizeAsync(Read(i.ToString()), timeout.Token)).ToArray();
        var pending = inbox.Pending;
        Assert.Equal(4, pending.Count);
        Assert.True(notices.Reader.TryRead(out _));
        Assert.False(notices.Reader.TryRead(out _));
        Assert.Equal(0, identity.Acquisitions);
        var first = pending.Single(p => p.Context.OperationId == "1");
        Assert.False(inbox.Decide(first.Id, InboxDecision.SignIn, "op"));
        Assert.True(inbox.Decide(first.Id, InboxDecision.AllowOnce, "op"));
        Assert.False(inbox.Decide(first.Id, InboxDecision.Remember, "op"));
        using var once = await calls[0];
        Assert.Null(once.Permit!.Grant);
        Assert.Equal(3, inbox.Pending.Count);
        Assert.True(inbox.Decide(inbox.Pending[0].Id, InboxDecision.Remember, "op"));
        var leases = await Task.WhenAll(calls.Skip(1));
        var grant = Assert.Single(await gate.ListAsync());
        Assert.Null(grant.ExpiresAt);
        Assert.All(leases, l => Assert.Equal(grant.Id, l.Permit!.Grant!.Id));
        Assert.Empty(inbox.Pending);
        Assert.True(await gate.RevokeAsync(grant.Id));
        await once.RequireAsync("read");
        foreach (var lease in leases)
        {
            await Assert.ThrowsAsync<Mofta7Exception>(() => lease.RequireAsync("read").AsTask());
            lease.Dispose();
        }
    }

    [Fact]
    public async Task CancellingARememberableReviewRetiresOnlyItsOwnChallengeImmediately()
    {
        using var inbox = new AuthenticationInbox();
        var gate = new ApprovalGate(new() { Remember = RememberPolicy.For(TimeSpan.FromDays(30)) }, inbox);
        var service = new AccessCoordinator(new(new TestIdentity()), gate);
        using var stop = new CancellationTokenSource();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var first = service.AuthorizeAsync(Read("one"), stop.Token);
        var stale = Assert.Single(inbox.Pending);
        var second = service.AuthorizeAsync(Read("two"), timeout.Token);
        Assert.Equal(2, inbox.Pending.Count);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.False(inbox.Decide(stale.Id, InboxDecision.Remember, "op"));
        var current = Assert.Single(inbox.Pending);
        Assert.Equal("two", current.Context.OperationId);
        Assert.True(inbox.Decide(current.Id, InboxDecision.AllowOnce, "op"));
        using var lease = await second;
        Assert.Empty(await gate.ListAsync());
    }

    [Fact]
    public async Task AutoModeNeverAnswersInteractiveAuthenticationOrMandatoryReview()
    {
        var identity = new TestIdentity();
        using var inbox = new AuthenticationInbox(new() { AllowAutoApproval = true });
        var gate = new ApprovalGate(new(), inbox);
        var service = new AccessCoordinator(new(identity), gate, inbox);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var waiting = service.AuthorizeAsync(Read(), timeout.Token);
        var stale = Assert.Single(inbox.Pending);
        Assert.False(inbox.Decide(stale.Id, InboxDecision.Remember, "op"));
        await inbox.SetAutoApproveAsync(true, "op");
        using var first = await waiting;
        Assert.Equal(ApprovalDecision.AutoApproved, first.Permit!.Decision);
        Assert.False(inbox.Decide(stale.Id, InboxDecision.Deny, "op"));
        using var next = await service.AuthorizeAsync(Read(), timeout.Token);
        Assert.Empty(await gate.ListAsync());
        identity.Expired = true;
        var renewals = Enumerable.Range(1, 4).Select(_ => next.GetTokenAsync(timeout.Token).AsTask()).ToArray();
        var signIn = Assert.Single(inbox.Pending);
        Assert.Equal(ChallengeKind.SignIn, signIn.Kind);
        Assert.False(inbox.Decide(signIn.Id, InboxDecision.AllowOnce, "op"));
        Assert.Equal(0, identity.Interactions);
        Assert.True(inbox.Decide(signIn.Id, InboxDecision.SignIn, "op"));
        await Task.WhenAll(renewals);
        Assert.Equal(1, identity.Interactions);
        var strict = new AccessCoordinator(new(identity), new(new() { Policy = ApprovalPolicy.EveryTime }, inbox));
        var denied = strict.AuthorizeAsync(Read(), timeout.Token);
        Assert.True(inbox.Decide(Assert.Single(inbox.Pending).Id, InboxDecision.Deny, "op"));
        Assert.Equal(AuthError.Denied, (await Assert.ThrowsAsync<Mofta7Exception>(() => denied)).Error);
        await inbox.SetAutoApproveAsync(false, "op");
        await first.RequireAsync("read");
    }

    [Fact]
    public async Task ExpiredChallengeCannotAnswerAnotherAttempt()
    {
        var identity = new TestIdentity();
        using var inbox = new AuthenticationInbox();
        await Assert.ThrowsAsync<Mofta7Exception>(() => inbox.SetAutoApproveAsync(true, "op").AsTask());
        var service = new AccessCoordinator(new(identity), new(new(), inbox), inbox,
            options: new() { Clock = identity.Clock, RequestTimeout = TimeSpan.FromMinutes(5) });
        var task = service.AuthorizeAsync(Read());
        var id = Assert.Single(inbox.Pending).Id;
        identity.Clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(AuthError.Expired, (await Assert.ThrowsAsync<Mofta7Exception>(() => task.WaitAsync(TimeSpan.FromSeconds(5)))).Error);
        using var cancel = new CancellationTokenSource();
        var next = service.AuthorizeAsync(Read(), cancel.Token);
        Assert.False(inbox.Decide(id, InboxDecision.AllowOnce, "op"));
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => next);
        Assert.Empty(inbox.Pending);
    }

    [Fact]
    public async Task SqliteRetainsModeAndGrantsButRecoversAbandonedWaitsAsInterrupted()
    {
        var dir = Directory.CreateTempSubdirectory();
        var identity = new TestIdentity();
        var context = AccessContext.Create(Read(), new(identity), identity.Current);
        var options = new ApprovalOptions { Remember = RememberPolicy.UntilRevoked };
        try
        {
            Guid id;
            using (var db = new SqliteJournal(dir.FullName))
            {
                Assert.Throws<IOException>(() => new SqliteJournal(dir.FullName));
                using var inbox = new AuthenticationInbox(new() { AllowAutoApproval = true }, db, db);
                var gate = new ApprovalGate(options, Remember, db);
                id = (await gate.ApproveAsync(context)).Grant!.Id;
                await inbox.SetAutoApproveAsync(true, "moderator");
                await db.WriteAsync(new(DateTimeOffset.UtcNow, AccessStage.AwaitingApproval, context));
            }
            using (var restored = new SqliteJournal(dir.FullName))
            {
                using var manual = new AuthenticationInbox(mode: restored);
                Assert.False(manual.AutoApprove);
                using var inbox = new AuthenticationInbox(new() { AllowAutoApproval = true }, restored, restored);
                Assert.True(inbox.AutoApprove);
                Assert.Empty(inbox.Pending);
                var gate = new ApprovalGate(options, null, restored);
                var ops = new InboxOperations(inbox, gate, restored);
                var row = Assert.Single(await ops.HistoryAsync(limit: 1));
                Assert.Equal(AccessStage.Interrupted, row.Event.Stage);
                Assert.Equal(2, (await ops.HistoryAsync(row.Sequence)).Count);
                var permit = await gate.ApproveAsync(context);
                Assert.Equal(ApprovalDecision.SavedGrant, permit.Decision);
                Assert.Equal(id, permit.Grant!.Id);
                Assert.Equal("p1", Assert.Single(await ops.GrantsAsync()).Context.Account!.Id);
                Assert.True(await ops.RevokeAsync(id, "operator"));
                Assert.Equal(AccessStage.GrantRevoked, (await ops.HistoryAsync())[0].Event.Stage);
                await inbox.SetAutoApproveAsync(false, "operator");
            }
            using var again = new SqliteJournal(dir.FullName);
            Assert.Empty(await again.ListAsync());
            Assert.Null(again.AutoApprovalReviewer);
            Assert.Single(await again.ReadAsync(), e => e.Event.Stage == AccessStage.Interrupted);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task WebhookOnlyReceivesAnOpaqueNotice()
    {
        var payload = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var hook = new WebhookNotifications(new("https://example.test/inbox"), new Handler(async (req, ct) =>
        {
            payload.TrySetResult(await req.Content!.ReadAsStringAsync(ct));
            return new(HttpStatusCode.NoContent);
        }), 1);
        using var inbox = new AuthenticationInbox(notifications: [hook]);
        using var stop = new CancellationTokenSource();
        var run = new AccessCoordinator(new(new TestIdentity()), new(new(), inbox)).AuthorizeAsync(Read("sensitive"), stop.Token);
        var body = await payload.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains(Assert.Single(inbox.Pending).Id.ToString(), body);
        Assert.DoesNotContain("sensitive", body);
        Assert.DoesNotContain("p1", body);
        Assert.DoesNotContain("https", body);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
    }

    [Fact]
    public async Task RestartOfComposedHostRetainsOnlyOptedInModeAndAudit()
    {
        var dir = Directory.CreateTempSubdirectory();
        ServiceProvider Open(bool enable)
        {
            var services = new ServiceCollection();
            services.AddMofta7().AddProvider(_ => new TestIdentity())
                .AddInbox(new() { AllowAutoApproval = true }).AddSqliteStore(dir.FullName, persistAutoApproval: enable).AddAudit();
            return services.BuildServiceProvider();
        }
        try
        {
            await using (var first = Open(true))
                await first.GetRequiredService<AuthenticationInbox>().SetAutoApproveAsync(true, "moderator");
            await using (var disabled = Open(false))
                Assert.False(disabled.GetRequiredService<AuthenticationInbox>().AutoApprove);
            await using var restored = Open(true);
            var ops = restored.GetRequiredService<InboxOperations>();
            Assert.True(ops.Inbox.AutoApprove);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var lease = await restored.GetRequiredService<AccessCoordinator>().AuthorizeAsync(Read(), deadline.Token);
            Assert.Equal("moderator", lease.Permit!.Reviewer);
            Assert.Contains(await ops.HistoryAsync(), r => r.Event.Stage == AccessStage.ApprovalModeChanged);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task NamedProvidersDoNotShareTokensAndMinimalSetupHasNoInbox()
    {
        var services = new ServiceCollection();
        var first = new TestIdentity();
        var other = new TestIdentity { Target = new("another", first.Target.Endpoint, first.Target.Scopes) };
        services.AddMofta7().AddProvider(_ => first).AddProvider(_ => other).UseMemoryTokenCache();
        await using var sp = services.BuildServiceProvider();
        var client = sp.GetRequiredService<Mofta7Client>();
        Assert.Null(sp.GetService<AuthenticationInbox>());
        Assert.Throws<InvalidOperationException>(() => client.Tokens());
        Assert.NotSame(await client.Tokens("test").GetTokenAsync(), await client.Tokens("another").GetTokenAsync());
    }

    [Fact]
    public async Task AuthenticatedDashboardAndApiRequireOperatorAndSameOriginMutations()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthentication("fixture").AddScheme<AuthenticationSchemeOptions, FixtureAuth>("fixture", _ => { });
        builder.Services.AddAuthorizationBuilder().AddPolicy("operator", p => p.RequireAuthenticatedUser().RequireRole("operator"));
        builder.Services.AddMofta7().AddProvider(_ => new TestIdentity()).AddInbox(new() { AllowAutoApproval = true })
            .AddApprovals(new() { Remember = RememberPolicy.Session }).AddAudit().AddTelemetry();
        await using var app = builder.Build();
        app.MapMofta7Inbox("operator", dashboard: true);
        await app.StartAsync();
        using var http = app.GetTestClient();
        const string api = "/mofta7/api";
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync(api)).StatusCode);
        http.DefaultRequestHeaders.Add("X-Fixture", "reader");
        Assert.Equal(HttpStatusCode.Forbidden, (await http.GetAsync(api)).StatusCode);
        http.DefaultRequestHeaders.Remove("X-Fixture");
        http.DefaultRequestHeaders.Add("X-Fixture", "operator");
        var dashboard = await http.GetAsync("/mofta7/");
        Assert.True(dashboard.IsSuccessStatusCode);
        Assert.True(dashboard.Headers.CacheControl!.NoStore);
        Assert.DoesNotContain("__NONCE__", await dashboard.Content.ReadAsStringAsync());
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var call = app.Services.GetRequiredService<AccessCoordinator>().AuthorizeAsync(Read(), deadline.Token);
        var pending = Assert.Single(app.Services.GetRequiredService<AuthenticationInbox>().Pending);
        var decision = $"{api}/requests/{pending.Id}/remember";
        Assert.Equal(HttpStatusCode.Forbidden, (await http.PostAsync(decision, null)).StatusCode);
        http.DefaultRequestHeaders.Add("X-Mofta7-Operator", "1");
        http.DefaultRequestHeaders.Add("Origin", "https://other.test");
        Assert.Equal(HttpStatusCode.Forbidden, (await http.PostAsync(decision, null)).StatusCode);
        http.DefaultRequestHeaders.Remove("Origin");
        Assert.Equal(HttpStatusCode.NoContent, (await http.PostAsync(decision, null)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await http.PostAsync(decision, null)).StatusCode);
        using var lease = await call;
        Assert.Equal("fixture-user", lease.Permit!.Reviewer);
        var json = await http.GetStringAsync(api);
        Assert.Contains("Ready", json);
        Assert.DoesNotContain("synthetic-", json);
        Assert.Equal(HttpStatusCode.NoContent, (await http.DeleteAsync($"{api}/grants/{lease.Permit.Grant!.Id}")).StatusCode);
        await Assert.ThrowsAsync<Mofta7Exception>(() => lease.GetTokenAsync().AsTask());
    }

    private sealed class FixtureAuth(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory log, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, log, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue("X-Fixture", out var role)) return Task.FromResult(AuthenticateResult.NoResult());
            var principal = new ClaimsPrincipal(new ClaimsIdentity([new(ClaimTypes.NameIdentifier, "fixture-user"),
                new(ClaimTypes.Role, role.ToString())], Scheme.Name));
            return Task.FromResult(AuthenticateResult.Success(new(principal, Scheme.Name)));
        }
    }
}

using System.Collections.Immutable;
using Mofta7.Coordination;
using Mofta7.Inbox;
using Mofta7.Policies;
using Mofta7.Sqlite;
using static Mofta7.Tests.CoordinationTests;

namespace Mofta7.Tests;

public class HostIntegrationTests
{
    [Fact]
    public async Task TrackedParticipantsCanDenyOrCancelOneRunAndShareOneExplicitSignIn()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var id = new TestIdentity
        {
            Current = null,
            DuringSignIn = ct => { started.TrySetResult(); return finish.Task.WaitAsync(ct); }
        };
        var audit = new MemoryAuditLog();
        var notifications = new NotificationChannel();
        using var inbox = new AuthenticationInbox(audit: audit, notifications: [notifications]);
        var service = new AccessCoordinator(new(id), signIn: inbox, audit: audit, options: new() { TrackSignInParticipants = true });
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var one = service.AuthorizeAsync(Read("one"), stop.Token);
        var two = service.AuthorizeAsync(Read("two"), timeout.Token);
        var three = service.AuthorizeAsync(Read("three"), timeout.Token);
        var pending = inbox.Pending;
        Assert.Equal(3, pending.Count);
        var group = Assert.Single(pending.Select(p => p.GroupId).Distinct());
        Assert.Equal(0, id.Interactions);
        Assert.True(inbox.Decide(pending.Single(p => p.Context.OperationId == "two").Id, InboxDecision.Deny, "op"));
        Assert.Equal(AuthError.Denied, (await Assert.ThrowsAsync<Mofta7Exception>(() => two)).Error);
        var selected = pending.Single(p => p.Context.OperationId == "one");
        Assert.True(inbox.TryDecide(selected.Id, InboxDecision.SignIn, "op", timeout.Token, out var completion));
        await started.Task.WaitAsync(timeout.Token);
        Assert.False(inbox.Decide(selected.Id, InboxDecision.SignIn, "op"));
        var late = service.AuthorizeAsync(Read("late"), timeout.Token);
        Assert.Equal(3, inbox.Pending.Count);
        Assert.All(inbox.Pending, p => { Assert.Equal("op", p.SigningInBy); Assert.Equal(group, p.GroupId); });
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => one);
        Assert.Equal(2, inbox.Pending.Count);
        Assert.True(notifications.Reader.TryRead(out _));
        Assert.False(notifications.Reader.TryRead(out _));
        finish.SetResult();
        await completion!.WaitAsync(timeout.Token);
        using var a = await three;
        using var b = await late;
        Assert.Empty(inbox.Pending);
        Assert.Equal(1, id.Interactions);
        Assert.Equal(2, (await audit.ReadAsync()).Count(r => r.Event.Stage == AccessStage.SignedIn && r.Event.GroupId == group));
    }

    [Fact]
    public async Task OperatorCancellationClosesTheSharedInteractionEvenWhileAProviderIsUnwinding()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var stop = new CancellationTokenSource();
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new TestIdentity
        {
            Current = null,
            DuringSignIn = _ => { running.SetResult(); return finish.Task; }
        };
        using var inbox = new AuthenticationInbox();
        var coordinator = new AccessCoordinator(new(provider), signIn: inbox, options: new() { TrackSignInParticipants = true });
        var first = coordinator.AuthorizeAsync(Read("first"), timeout.Token);
        var sibling = coordinator.AuthorizeAsync(Read("second"), timeout.Token);
        var challenge = inbox.Pending[0];
        Assert.True(inbox.TryDecide(challenge.Id, InboxDecision.SignIn, "op", stop.Token, out var interaction));
        await running.Task.WaitAsync(timeout.Token);
        try
        {
            await stop.CancelAsync();
            foreach (var task in new Task[] { first, sibling, interaction! })
            {
                var failure = await Assert.ThrowsAsync<Mofta7Exception>(() => task.WaitAsync(timeout.Token));
                Assert.Equal(AuthError.InteractionCancelled, failure.Error);
            }
            Assert.Empty(inbox.Pending);
            Assert.False(inbox.Decide(challenge.Id, InboxDecision.SignIn, "op"));
            Assert.Equal(0, provider.Acquisitions);
        }
        finally { finish.TrySetResult(); }
    }

    [Fact]
    public async Task IndependentRenewalsHaveDistinctAuditAndPendingIdsAndKeepHostAttribution()
    {
        var identity = new TestIdentity();
        var audit = new MemoryAuditLog();
        using var inbox = new AuthenticationInbox(audit: audit);
        var service = new AccessCoordinator(new(identity), signIn: inbox, audit: audit, options: new() { TrackSignInParticipants = true });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var lease = await service.AuthorizeAsync(new("app", "run", "step", ["read"])
        { Attributes = ImmutableDictionary<string, string>.Empty.Add("version", "v2") }, timeout.Token);
        int attempts = 0;
        ValueTask<BearerToken> Get(string account, CancellationToken ct)
        {
            Interlocked.Increment(ref attempts);
            if (identity.Interactions == 0) throw new Mofta7Exception(AuthError.InteractionRequired);
            return ValueTask.FromResult(new BearerToken("fixture", DateTimeOffset.UtcNow.AddHours(1), account));
        }
        await Assert.ThrowsAsync<Mofta7Exception>(() => lease.AcquireCredentialAsync("write", Get).AsTask());
        var work = Enumerable.Range(0, 4).Select(_ => lease.AcquireCredentialAsync("read", Get).AsTask()).ToArray();
        var pending = inbox.Pending;
        Assert.Equal(4, pending.Select(p => p.Context.RequestId).Distinct().Count());
        Assert.Single(pending.Select(p => p.GroupId).Distinct());
        Assert.All(pending, p =>
        {
            Assert.Equal(lease.Context.RequestId, p.Context.ParentRequestId);
            Assert.Equal("read", p.Context.Capability);
            Assert.Equal("v2", p.Context.Attributes["version"]);
        });
        Assert.True(inbox.Decide(pending[0].Id, InboxDecision.SignIn, "operator"));
        await Task.WhenAll(work);
        Assert.Equal(1, identity.Interactions);
        Assert.Equal(8, attempts);
        Assert.Equal(4, (await audit.ReadAsync()).Count(r => r.Event.Stage == AccessStage.TokenAcquired && r.Event.Capability == "read"));
    }

    [Fact]
    public async Task JournalAdoptsOnlyProvenScopesAtomicallyAndNeverResurrectsARevokedImport()
    {
        var directory = Directory.CreateTempSubdirectory();
        var identity = new TestIdentity();
        var source = new TokenSource(identity);
        var original = AccessContext.Create(Read(), source, identity.Current);
        var now = identity.Clock.GetUtcNow();
        var grant = new ApprovalGrant(original.RequestId, "old:read:p1", original with { Account = null }, "reviewer",
            now.AddDays(-4), now.AddDays(3));
        var options = new ApprovalOptions { Remember = RememberPolicy.For(TimeSpan.FromDays(30)) };
        SqliteJournal Open() => new(directory.FullName, "old.db", identity.Clock)
        {
            ImportedScope = c => "old:" + c.Context.Capabilities[0] + ":" + c.Context.Account!.Id
        };
        void Import(SqliteJournal.ImportSession session)
        {
            session.AddHistory(new(41, new(now, AccessStage.Validating, original)));
            session.AddMode(now, true, "operator");
            session.AddUnboundGrant(grant);
        }
        try
        {
            using (var db = Open())
            {
                Assert.Throws<IOException>(() => db.ImportOnce("upgrade", s => { Import(s); throw new IOException(); }));
                Assert.Empty(await db.ReadAsync());
                Assert.Empty(await db.ListAsync());
                Assert.Null(db.AutoApprovalReviewer);
                Assert.True(db.ImportOnce("upgrade", Import));
                Assert.Equal("operator", db.AutoApprovalReviewer);
                Assert.Equal(AccessStage.Interrupted, (await db.ReadAsync())[0].Event.Stage);
                Assert.Equal(41, Assert.Single(await db.ReadAsync(42)).Sequence);
                var gate = new ApprovalGate(options, store: db, clock: identity.Clock);
                foreach (var other in new[] { original with { Account = new("p2") }, original with { Action = "other" },
                    original with { Capabilities = ["read", "write"] }, original with { Endpoint = "https://other.test" } })
                    await Assert.ThrowsAsync<Mofta7Exception>(() => gate.ApproveAsync(other).AsTask());
                var permit = await gate.ApproveAsync(original with { RequestId = Guid.NewGuid(), OperationId = "new-run" });
                Assert.Equal(ApprovalDecision.SavedGrant, permit.Decision);
                Assert.Equal(grant.Id, permit.Grant!.Id);
                Assert.Equal(grant.ExpiresAt, permit.Grant.ExpiresAt);
                Assert.Equal(original.OperationId, permit.Grant.Context.OperationId);
                Assert.True(db.RevokeWithAudit(grant.Id, "admin"));
                Assert.False(db.RevokeWithAudit(grant.Id, "admin"));
                await Assert.ThrowsAsync<Mofta7Exception>(() => permit.EnsureActiveAsync().AsTask());
            }
            using var restored = Open();
            Assert.False(restored.ImportOnce("upgrade", Import));
            Assert.Empty(await restored.ListAsync());
            Assert.Equal(AccessStage.GrantRevoked, (await restored.ReadAsync())[0].Event.Stage);
            var check = new ApprovalGate(options, store: restored);
            await Assert.ThrowsAsync<Mofta7Exception>(() => check.ApproveAsync(original).AsTask());
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task LongerImportedGrantIsCappedAtTheNewLifetimeMeasuredFromOriginalApproval()
    {
        var directory = Directory.CreateTempSubdirectory();
        var provider = new TestIdentity();
        var context = AccessContext.Create(Read(), new(provider), provider.Current);
        var now = provider.Clock.GetUtcNow();
        var original = new ApprovalGrant(context.RequestId, "earlier", context, "op", now.AddDays(-6), now.AddDays(14));
        var options = new ApprovalOptions { Remember = RememberPolicy.For(TimeSpan.FromDays(7)) };
        try
        {
            using var db = new SqliteJournal(directory.FullName, provider.Clock) { ImportedScope = _ => "earlier" };
            db.ImportOnce("upgrade", session => session.AddUnboundGrant(original));
            var gate = new ApprovalGate(options, store: db, clock: provider.Clock);
            var permit = await gate.ApproveAsync(context);
            Assert.Equal(now.AddDays(1), permit.Grant!.ExpiresAt);
            provider.Clock.Advance(TimeSpan.FromDays(1));
            await Assert.ThrowsAsync<Mofta7Exception>(() => permit.EnsureActiveAsync().AsTask());
            await Assert.ThrowsAsync<Mofta7Exception>(() => gate.ApproveAsync(context).AsTask());
            Assert.Empty(await gate.ListAsync());
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task HostCredentialPreflightDoesNotAllowASwitchedAccountToReachDiscovery()
    {
        var provider = new TestIdentity();
        int checks = 0;
        var options = new CoordinationOptions
        {
            VerifyAccount = (_, _) => ++checks == 1 ? throw new Mofta7Exception(AuthError.InteractionRequired) :
                ValueTask.FromResult(new Account("different"))
        };
        var coordinator = new AccessCoordinator(new(provider), options: options,
            signIn: new DelegateSignInHandler((_, _) => Task.FromResult(new SignInAnswer(true, "op"))));
        var failure = await Assert.ThrowsAsync<Mofta7Exception>(() => coordinator.AuthorizeAsync(Read(),
            (_, _) => throw new InvalidOperationException("discovery must not run"), default));
        Assert.Equal(AuthError.AccountChanged, failure.Error);
        Assert.Equal(1, provider.Interactions);
        Assert.Equal(2, checks);
    }

    [Fact]
    public async Task ProvisionalLeaseIsNeverReadyAfterRevocationDuringDiscovery()
    {
        var audit = new MemoryAuditLog();
        var gate = new ApprovalGate(new() { Remember = RememberPolicy.Session }, Remember);
        var service = new AccessCoordinator(new(new TestIdentity()), gate, audit: audit);
        AccessLease? provisional = null;
        var failure = await Assert.ThrowsAsync<Mofta7Exception>(() => service.AuthorizeAsync(Read(), async (lease, ct) =>
        {
            provisional = lease;
            await lease.RequireAsync("read", ct);
            Assert.True(await gate.RevokeAsync(lease.Permit!.Grant!.Id, ct));
        }, default));
        Assert.Equal(AuthError.Revoked, failure.Error);
        Assert.True(provisional!.Lifetime.IsCancellationRequested);
        Assert.DoesNotContain(await audit.ReadAsync(), row => row.Event.Stage == AccessStage.Ready);
    }

    [Fact]
    public async Task CredentialDeadlineDoesNotReleaseALateTokenOrRetryAnOperation()
    {
        var id = new TestIdentity();
        var service = new AccessCoordinator(new(id), options: new() { Clock = id.Clock, RequestTimeout = TimeSpan.FromSeconds(10) });
        using var lease = await service.AuthorizeAsync(Read());
        var finish = new TaskCompletionSource<BearerToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        int attempts = 0;
        var pending = lease.AcquireCredentialAsync("read", (_, _) => { attempts++; return new(finish.Task); }).AsTask();
        id.Clock.Advance(TimeSpan.FromSeconds(11));
        var failure = await Assert.ThrowsAsync<Mofta7Exception>(() => pending.WaitAsync(TimeSpan.FromSeconds(5)));
        finish.SetResult(new("late", id.Clock.GetUtcNow().AddMinutes(30), "p1"));
        Assert.Equal(AuthError.Expired, failure.Error);
        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task RecoveryDistinguishesUnfinishedAdmissionFromCompletedRenewal()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var id = new TestIdentity();
            var initial = AccessContext.Create(Read(), new(id), id.Current);
            var renewal = initial with { ParentRequestId = initial.RequestId, RequestId = Guid.NewGuid() };
            using (var db = new SqliteJournal(dir.FullName))
            {
                await db.WriteAsync(new(DateTimeOffset.UtcNow, AccessStage.TokenAcquired, initial));
                await db.WriteAsync(new(DateTimeOffset.UtcNow, AccessStage.TokenAcquired, renewal));
            }
            using var restored = new SqliteJournal(dir.FullName);
            var interrupted = Assert.Single(await restored.ReadAsync(), row => row.Event.Stage == AccessStage.Interrupted);
            Assert.Equal(initial.RequestId, interrupted.Event.Context!.RequestId);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task AdmissionDeadlineIncludesValidationAndDisposesLateLease()
    {
        var id = new TestIdentity();
        var service = new AccessCoordinator(new(id), options: new() { Clock = id.Clock, RequestTimeout = TimeSpan.FromSeconds(20) });
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempt = service.AuthorizeAsync(Read(), (_, _) => finish.Task, default);
        id.Clock.Advance(TimeSpan.FromSeconds(21));
        var failure = await Assert.ThrowsAsync<Mofta7Exception>(() => attempt.WaitAsync(TimeSpan.FromSeconds(5)));
        finish.SetResult();
        Assert.Equal(AuthError.Expired, failure.Error);
    }
}

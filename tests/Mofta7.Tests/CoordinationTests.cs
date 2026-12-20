using Mofta7.Coordination;
using Mofta7.Policies;

namespace Mofta7.Tests;

public class CoordinationTests
{
    internal static AccessRequest Read(string run = "run") => new("sample", run, "report", ["read"], revision: "v1");
    internal static readonly DelegateReviewer Remember = new((_, _) => Task.FromResult(new ApprovalAnswer(ApprovalDecision.Remember, "op")));

    [Fact]
    public async Task AcceptedDenialSurvivesConcurrentRememberWhileTheReviewerFinishesRecordingIt()
    {
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reviewer = new DelegateReviewer(async (challenge, ct) =>
        {
            if (challenge.Context.OperationId == "other") return new(ApprovalDecision.Remember, "operator");
            using var registration = ct.Register(() => retired.TrySetResult());
            await finish.Task;
            return new(ApprovalDecision.Deny, "operator");
        });
        var identity = new TestIdentity();
        var gate = new ApprovalGate(new() { Remember = RememberPolicy.Session }, reviewer);
        var service = new AccessCoordinator(new(identity), gate);
        var denied = service.AuthorizeAsync(Read());
        using var other = await service.AuthorizeAsync(Read("other"));
        await retired.Task.WaitAsync(TimeSpan.FromSeconds(5));
        finish.SetResult();
        var failure = await Assert.ThrowsAsync<Mofta7Exception>(() => denied.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(AuthError.Denied, failure.Error);
        Assert.Equal(1, identity.Acquisitions);
    }

    [Fact]
    public async Task NoReviewPolicyCannotTurnCachedCredentialsIntoAccess()
    {
        var id = new TestIdentity();
        var tokens = new TokenSource(id, new MemoryTokenCache());
        _ = await tokens.GetTokenAsync();
        var policy = ApprovalPolicy.All(ApprovalPolicy.Automatic, ApprovalPolicy.Decide(c =>
            c.Capabilities.Contains("delete") ? ApprovalRequirement.Deny : ApprovalRequirement.Allow));
        var service = new AccessCoordinator(tokens, new(new() { Policy = policy }));
        var failure = await Assert.ThrowsAsync<Mofta7Exception>(() => service.AuthorizeAsync(new("sample", "1", "delete", ["delete"])));
        Assert.Equal(AuthError.Denied, failure.Error);
        using var lease = await service.AuthorizeAsync(Read());
        Assert.Equal(ApprovalDecision.AutoApproved, lease.Permit!.Decision);
        await lease.RequireAsync("read");
        await Assert.ThrowsAsync<Mofta7Exception>(() => lease.RequireAsync("READ").AsTask());
        Assert.Equal(1, id.Acquisitions);
        var strict = new AccessCoordinator(tokens, new(new() { Policy = ApprovalPolicy.EveryTime }, Remember));
        await Assert.ThrowsAsync<Mofta7Exception>(() => strict.AuthorizeAsync(Read()));
    }

    [Fact]
    public async Task ChangedPolicyAndAccountRetireLiveLeases()
    {
        var required = ApprovalRequirement.Allow;
        var id = new TestIdentity();
        var service = new AccessCoordinator(new(id), new(new() { Policy = ApprovalPolicy.Decide(_ => required) }));
        using var first = await service.AuthorizeAsync(Read());
        required = ApprovalRequirement.Review;
        var failure = await Assert.ThrowsAsync<Mofta7Exception>(() => first.GetTokenAsync().AsTask());
        Assert.Equal(AuthError.Denied, failure.Error);
        required = ApprovalRequirement.Allow;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.GetTokenAsync().AsTask());
        using var second = await service.AuthorizeAsync(Read());
        id.Current = new("p2");
        var changed = await Assert.ThrowsAsync<Mofta7Exception>(() => second.GetTokenAsync().AsTask());
        Assert.Equal(AuthError.AccountChanged, changed.Error);
        Assert.Equal(2, id.Acquisitions);
    }

    [Fact]
    public async Task ExpiryRevocationAndRegrantAreIndependentFromTokenCache()
    {
        var id = new TestIdentity();
        var gate = new ApprovalGate(new() { Remember = RememberPolicy.For(TimeSpan.FromDays(7)) }, Remember, clock: id.Clock);
        var service = new AccessCoordinator(new(id, new MemoryTokenCache(), clock: id.Clock), gate, options: new() { Clock = id.Clock });
        using var first = await service.AuthorizeAsync(Read());
        using var second = await service.AuthorizeAsync(Read("another-operation"));
        Assert.Equal(ApprovalDecision.SavedGrant, second.Permit!.Decision);
        Assert.Equal(first.Permit!.Grant!.Id, second.Permit.Grant!.Id);
        id.Clock.Advance(TimeSpan.FromDays(7));
        Assert.Empty(await gate.ListAsync());
        Assert.Equal(AuthError.Expired, (await Assert.ThrowsAsync<Mofta7Exception>(() => first.GetTokenAsync().AsTask())).Error);
        using var renewed = await service.AuthorizeAsync(Read());
        Assert.True(await gate.RevokeAsync(renewed.Permit!.Grant!.Id));
        using var replacement = await service.AuthorizeAsync(Read());
        Assert.False(await gate.RevokeAsync(renewed.Permit.Grant.Id));
        Assert.Equal(AuthError.Revoked, (await Assert.ThrowsAsync<Mofta7Exception>(() => renewed.GetTokenAsync().AsTask())).Error);
        Assert.NotEqual(renewed.Permit.Grant.Id, replacement.Permit!.Grant!.Id);
    }

    [Fact]
    public async Task AbsoluteLimitAndSessionAreHonoredEvenWithAPersistentStore()
    {
        var store = new MemoryApprovalStore();
        var id = new TestIdentity();
        var context = AccessContext.Create(Read(), new(id), id.Current);
        var deadline = id.Clock.GetUtcNow().AddHours(1);
        var options = new ApprovalOptions { SelectLifetime = c => c.Application == "sample" ? RememberPolicy.Session : RememberPolicy.Until(deadline) };
        var gate = new ApprovalGate(options, Remember, store, id.Clock);
        var session = await gate.ApproveAsync(context);
        Assert.True(session.Grant!.SessionOnly);
        Assert.Empty(await store.ListAsync(default));
        var absolute = await gate.ApproveAsync(context with { Application = "other" });
        Assert.Equal(deadline, absolute.Grant!.ExpiresAt);
        var next = new ApprovalGate(options, null, store, id.Clock);
        await Assert.ThrowsAsync<Mofta7Exception>(() => next.ApproveAsync(context).AsTask());
        Assert.Equal(ApprovalDecision.SavedGrant, (await next.ApproveAsync(context with { Application = "other" })).Decision);
        id.Clock.Advance(TimeSpan.FromHours(1));
        Assert.Empty(await next.ListAsync());
        await Assert.ThrowsAsync<Mofta7Exception>(() => absolute.EnsureActiveAsync().AsTask());
    }

    [Fact]
    public async Task ScopesAreStableAcrossOperationsAndIsolateAccountsPermissionsAndRevisions()
    {
        var identity = new TestIdentity();
        var context = AccessContext.Create(Read(), new(identity), identity.Current);
        var options = new ApprovalOptions { Remember = RememberPolicy.UntilRevoked };
        var gate = new ApprovalGate(options, Remember);
        var original = await gate.ApproveAsync(context);
        Assert.Equal(ApprovalDecision.SavedGrant, (await gate.ApproveAsync(context with { OperationId = "new-run" })).Decision);
        foreach (var other in new[] { context with { Account = new("p2") }, context with { Revision = "v2" },
            context with { Purpose = "different" }, context with { Binding = "other-resource" }, context with { Capabilities = ["read", "write"] },
            context with { Application = "other" }, context with { Action = "other" }, context with { Initiator = "alice" } })
        {
            var permit = await gate.ApproveAsync(other);
            Assert.Equal(ApprovalDecision.Remember, permit.Decision);
            Assert.NotEqual(original.Grant!.Id, permit.Grant!.Id);
        }
        var custom = new ApprovalGate(options with { Scope = c => c.Revision! }, Remember);
        await custom.ApproveAsync(context);
        Assert.Equal(ApprovalDecision.SavedGrant, (await custom.ApproveAsync(context with { Action = "other" })).Decision);
        Assert.Equal(ApprovalDecision.Remember, (await custom.ApproveAsync(context with { Capabilities = ["other"] })).Decision);
    }

    [Fact]
    public async Task SingleSignInSharedAcrossRunsWithIndependentCancellationAndAudit()
    {
        var pending = new TaskCompletionSource<SignInAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
        var identity = new TestIdentity { Current = null };
        var audit = new MemoryAuditLog();
        var prompts = 0;
        var service = new AccessCoordinator(new(identity), new(new() { Policy = ApprovalPolicy.Automatic }),
            new DelegateSignInHandler((_, ct) => { Interlocked.Increment(ref prompts); return pending.Task.WaitAsync(ct); }), audit);
        using var stop = new CancellationTokenSource();
        var cancelled = service.AuthorizeAsync(Read("cancel"), stop.Token);
        var group = Enumerable.Range(1, 4).Select(i => service.AuthorizeAsync(Read(i.ToString()))).ToArray();
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        Assert.Equal(1, prompts);
        Assert.Equal(0, identity.Interactions);
        pending.SetResult(new(true, "op"));
        var leases = await Task.WhenAll(group).WaitAsync(TimeSpan.FromSeconds(5));
        foreach (var lease in leases) lease.Dispose();
        Assert.Equal(1, identity.Interactions);
        var events = (await audit.ReadAsync(limit: 200)).Select(row => row.Event).ToArray();
        Assert.Equal(4, events.Where(e => e.Stage == AccessStage.Ready).Select(e => e.Context!.OperationId).Distinct().Count());
        Assert.Single(events, e => e.Stage == AccessStage.Cancelled);
        Assert.DoesNotContain("synthetic-", System.Text.Json.JsonSerializer.Serialize(events));
    }

    [Fact]
    public async Task ExplicitSignInDoesNotApproveAndSilentOnlyNeverPrompts()
    {
        var identity = new TestIdentity { Current = null };
        var silent = new AccessCoordinator(new(identity));
        var failure = await Assert.ThrowsAsync<Mofta7Exception>(() => silent.AuthorizeAsync(Read()));
        Assert.Equal(AuthError.InteractionRequired, failure.Error);
        Assert.Equal(0, identity.Interactions);
        var manual = new AccessCoordinator(new(identity), new(new()), new DelegateSignInHandler((_, _) => Task.FromResult(new SignInAnswer(true, "op"))));
        failure = await Assert.ThrowsAsync<Mofta7Exception>(() => manual.AuthorizeAsync(Read()));
        Assert.Equal(AuthError.Denied, failure.Error);
        Assert.Equal(1, identity.Interactions);
        Assert.Equal(0, identity.Acquisitions);
    }

    [Fact]
    public async Task TimeoutDuringReauthenticationStopsProviderAndNeverRetriesBusinessOperations()
    {
        var id = new TestIdentity();
        var service = new AccessCoordinator(new(id), signIn: new DelegateSignInHandler((_, _) => Task.FromResult(new SignInAnswer(true, "op"))),
            options: new() { Clock = id.Clock, InteractionTimeout = TimeSpan.FromMinutes(1) });
        using var lease = await service.AuthorizeAsync(Read());
        id.Expired = true;
        id.DuringSignIn = ct => Task.Delay(Timeout.Infinite, ct);
        var renewal = lease.GetTokenAsync().AsTask();
        id.Clock.Advance(TimeSpan.FromMinutes(1));
        var failure = await Assert.ThrowsAsync<Mofta7Exception>(() => renewal.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(AuthError.Expired, failure.Error);
        Assert.Equal(2, id.Acquisitions);
        Assert.Equal(1, id.Interactions);
    }
}

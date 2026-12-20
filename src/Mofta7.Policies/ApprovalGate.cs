namespace Mofta7.Policies;

/// <summary>One execution's decision. Check again at each dispatch; a re-grant never revives an old permit.</summary>
public sealed class ApprovalPermit
{
    private readonly Func<CancellationToken, ValueTask> _validate;

    internal ApprovalPermit(ApprovalDecision decision, string reviewer, ApprovalGrant? grant,
        Func<CancellationToken, ValueTask> validate) =>
        (Decision, Reviewer, Grant, _validate) = (decision, reviewer, grant, validate);

    public ApprovalDecision Decision { get; }
    public string Reviewer { get; }
    public ApprovalGrant? Grant { get; }
    public ValueTask EnsureActiveAsync(CancellationToken cancellationToken = default) => _validate(cancellationToken);
}

/// <summary>Share a gate within one operator domain. Session grants live only for this instance.</summary>
public sealed class ApprovalGate
{
    private readonly ApprovalOptions _options;
    private readonly IApprovalReviewer? _reviewer;
    private readonly IApprovalStore _store;
    private readonly MemoryApprovalStore _session = new();
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _serial = new(1, 1);
    private readonly Dictionary<string, Group> _groups = new(StringComparer.Ordinal);

    private sealed class Group
    {
        public int Waiting;
        public TaskCompletionSource<ApprovalGrant> Saved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public ApprovalGate(ApprovalOptions options, IApprovalReviewer? reviewer = null, IApprovalStore? store = null,
        TimeProvider? clock = null)
    {
        _options = options;
        _reviewer = reviewer;
        _store = store ?? new MemoryApprovalStore();
        _clock = clock ?? TimeProvider.System;
    }

    private IApprovalStore Store(bool sessionOnly) => sessionOnly ? _session : _store;

    public async ValueTask<IReadOnlyList<ApprovalGrant>> ListAsync(CancellationToken cancellationToken = default)
    {
        var persisted = await _store.ListAsync(cancellationToken).ConfigureAwait(false);
        var session = await _session.ListAsync(cancellationToken).ConfigureAwait(false);
        var now = _clock.GetUtcNow();
        return [.. persisted.Concat(session).Where(g => g.IsActive(now)).OrderByDescending(g => g.Created)];
    }

    public async ValueTask<bool> RevokeAsync(Guid id, CancellationToken cancellationToken = default) =>
        await _session.RevokeAsync(id, cancellationToken).ConfigureAwait(false) ||
        await _store.RevokeAsync(id, cancellationToken).ConfigureAwait(false);

    private RememberPolicy Lifetime(AccessContext context) => _options.SelectLifetime?.Invoke(context) ?? _options.Remember;

    private string Scope(AccessContext context, RememberPolicy lifetime) => Metadata.Fingerprint(
        "mofta7:grant:v1", context.Application, context.Initiator, context.Binding, context.Account!.Id,
        context.Capabilities, Metadata.Required(_options.Scope(context)), lifetime.Kind, lifetime.Duration?.Ticks, lifetime.ExpiresAt);

    public async ValueTask<ApprovalPermit> ApproveAsync(AccessContext context, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (context.Account == null) throw new Mofta7Exception(AuthError.InteractionRequired);
        var required = await _options.Policy.EvaluateAsync(context, cancellationToken).ConfigureAwait(false);
        if (required == ApprovalRequirement.Allow) return Permit(context, ApprovalDecision.AutoApproved, "policy", byPolicy: true);
        if (required is not (ApprovalRequirement.Review or ApprovalRequirement.RequireExplicit))
            throw new Mofta7Exception(AuthError.Denied);

        var flexible = required == ApprovalRequirement.Review;
        var lifetime = flexible ? Lifetime(context) : RememberPolicy.Disabled;
        if (lifetime.ExpiresAt <= _clock.GetUtcNow()) lifetime = RememberPolicy.Disabled;
        var scope = Scope(context, lifetime);
        var challenge = new ApprovalChallenge(context, scope, lifetime, flexible);
        if (lifetime.Kind == RetentionKind.Disabled)
            return ResolveOnce(challenge, await ReviewAsync(challenge, cancellationToken, cancellationToken).ConfigureAwait(false));

        var session = lifetime.Kind == RetentionKind.Session;
        var store = Store(session);
        Group group;
        // Serialize only lookup, registration and saving. Independent attempts never wait behind a human.
        await _serial.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var saved = await store.FindForReviewAsync(challenge, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (saved != null && saved.Scope == scope && saved.SessionOnly == session && saved.IsActive(_clock.GetUtcNow()) &&
                saved.Context.Account != null && Scope(saved.Context, lifetime) == scope)
                return Permit(context, ApprovalDecision.SavedGrant, saved.Reviewer, saved);
            if (!_groups.TryGetValue(scope, out group!)) _groups.Add(scope, group = new());
            group.Waiting++;
        }
        finally { _serial.Release(); }

        try
        {
            using var pending = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            // A newly saved grant retires *unanswered* prompts. If the reviewer already accepted a
            // denial, it must be allowed to finish recording it even when another caller saves first.
            var review = ReviewAsync(challenge, pending.Token, cancellationToken);
            await Task.WhenAny(review, group.Saved.Task).ConfigureAwait(false);
            // WaitAsync can finish inline on caller cancellation before the linked source's callback runs.
            // Retire the challenge explicitly; disposing the link first would leave the reviewer waiting.
            if (!review.IsCompleted || cancellationToken.IsCancellationRequested) await pending.CancelAsync().ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            ApprovalAnswer answer;
            try { answer = await review.ConfigureAwait(false); }
            catch (OperationCanceledException ex) when (group.Saved.Task.IsCompletedSuccessfully &&
                !cancellationToken.IsCancellationRequested && pending.IsCancellationRequested && ex.CancellationToken == pending.Token)
            {
                var shared = await group.Saved.Task.ConfigureAwait(false);
                return Permit(context, ApprovalDecision.SavedGrant, shared.Reviewer, shared);
            }

            if (answer.Decision != ApprovalDecision.Remember) return ResolveOnce(challenge, answer);
            await _serial.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (group.Saved.Task.IsCompletedSuccessfully)
                {
                    var existing = await group.Saved.Task.ConfigureAwait(false);
                    return Permit(context, ApprovalDecision.SavedGrant, existing.Reviewer, existing);
                }
                var now = _clock.GetUtcNow();
                var until = lifetime.Duration is { } duration ? now.Add(duration) : lifetime.ExpiresAt;
                if (until <= now) throw new Mofta7Exception(AuthError.Expired);
                var grant = new ApprovalGrant(Guid.NewGuid(), scope, context, Metadata.Required(answer.Reviewer), now, until, session);
                await store.SaveAsync(grant, cancellationToken).ConfigureAwait(false);
                _groups.Remove(scope);
                group.Saved.TrySetResult(grant);
                return Permit(context, ApprovalDecision.Remember, grant.Reviewer, grant);
            }
            finally { _serial.Release(); }
        }
        finally
        {
            await _serial.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                if (--group.Waiting == 0 && _groups.GetValueOrDefault(scope) == group) _groups.Remove(scope);
            }
            finally { _serial.Release(); }
        }
    }

    private async Task<ApprovalAnswer> ReviewAsync(ApprovalChallenge challenge, CancellationToken reviewToken, CancellationToken caller)
    {
        if (_reviewer == null) throw new Mofta7Exception(AuthError.Denied);
        var answer = await _reviewer.ReviewAsync(challenge, reviewToken).WaitAsync(caller).ConfigureAwait(false);
        caller.ThrowIfCancellationRequested();
        return answer;
    }

    private ApprovalPermit ResolveOnce(ApprovalChallenge challenge, ApprovalAnswer answer) => answer.Decision switch
    {
        ApprovalDecision.AllowOnce => Permit(challenge.Context, answer.Decision, answer.Reviewer),
        ApprovalDecision.AutoApproved when challenge.AllowsAutomatic => Permit(challenge.Context, answer.Decision, answer.Reviewer),
        _ => throw new Mofta7Exception(AuthError.Denied)
    };

    private ApprovalPermit Permit(AccessContext context, ApprovalDecision decision, string reviewer,
        ApprovalGrant? grant = null, bool byPolicy = false) =>
        new(decision, Metadata.Required(reviewer), grant, async ct =>
        {
            ct.ThrowIfCancellationRequested();
            var required = await _options.Policy.EvaluateAsync(context, ct).ConfigureAwait(false);
            if (!Enum.IsDefined(required) || required == ApprovalRequirement.Deny ||
                (required == ApprovalRequirement.RequireExplicit && decision != ApprovalDecision.AllowOnce) ||
                (required != ApprovalRequirement.Allow && byPolicy))
                throw new Mofta7Exception(AuthError.Denied);
            if (grant == null) return;
            if (Scope(context, Lifetime(context)) != grant.Scope ||
                (await Store(grant.SessionOnly).FindAsync(grant.Scope, ct).ConfigureAwait(false))?.Id != grant.Id)
                throw new Mofta7Exception(AuthError.Revoked);
            if (!grant.IsActive(_clock.GetUtcNow())) throw new Mofta7Exception(AuthError.Expired);
        });
}

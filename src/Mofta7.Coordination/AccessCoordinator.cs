using Mofta7.Policies;

namespace Mofta7.Coordination;

/// <summary>One reusable coordinator per token source and trust domain. Omit signIn for silent-only operation.</summary>
public sealed class AccessCoordinator
{
    private readonly TokenSource _source;
    private readonly ApprovalGate? _approvals;
    private readonly IAuditSink? _audit;
    private readonly CoordinationOptions _options;
    private readonly SignIns _signIns;

    public AccessCoordinator(TokenSource source, ApprovalGate? approvals = null, ISignInHandler? signIn = null,
        IAuditSink? audit = null, CoordinationOptions? options = null)
    {
        _source = source;
        _approvals = approvals;
        _audit = audit;
        _options = options ?? new();
        foreach (var timeout in new[] { _options.RequestTimeout, _options.InteractionTimeout })
            if (timeout is { } t && (t <= TimeSpan.Zero || t.TotalMilliseconds > uint.MaxValue - 1))
                throw new ArgumentOutOfRangeException(nameof(options), "Provide a positive timer interval or null.");
        _signIns = new(source, signIn, _options, audit);
    }

    public TokenTarget Target => _source.Target;

    /// <summary>One attempt. The caller token remains attached to the lease until disposal.</summary>
    public async Task<AccessLease> AuthorizeAsync(AccessRequest request, CancellationToken cancellationToken = default)
    {
        using var timer = Deadline();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timer?.Token ?? default);
        var ct = linked.Token;
        var context = AccessContext.Create(request, _source);
        AccessLease? lease = null;
        try
        {
            ct.ThrowIfCancellationRequested();
            await LogAsync(context, AccessStage.Checking).ConfigureAwait(false);
            var version = _source.SignInVersion;
            var account = await _source.GetAccountAsync(ct).ConfigureAwait(false);
            var initialSignIn = account == null;
            if (initialSignIn)
            {
                await _signIns.JoinAsync(context, version, ct).ConfigureAwait(false);
                account = await _source.GetAccountAsync(ct).ConfigureAwait(false) ?? throw new Mofta7Exception(AuthError.InteractionRequired);
            }
            context = context with { Account = account };
            ApprovalPermit? permit = null;
            if (_approvals != null)
            {
                await LogAsync(context, AccessStage.Evaluating).ConfigureAwait(false);
                permit = await _approvals.ApproveAsync(context, ct).ConfigureAwait(false);
                await LogAsync(context, AccessStage.Approved, permit).ConfigureAwait(false);
            }

            lease = new(this, context, permit, cancellationToken);
            if (_options.VerifyTokenOnAdmission)
                _ = await AcquireAsync(lease, !initialSignIn, ct).ConfigureAwait(false);
            else await ValidateAsync(lease, ct).ConfigureAwait(false);
            await LogAsync(context, AccessStage.Ready, permit).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return lease;
        }
        catch (Exception error)
        {
            lease?.Dispose();
            await FailureAsync(context, error, timer, cancellationToken).ConfigureAwait(false);
            throw;
        }
    }

    internal async ValueTask<BearerToken> GetTokenAsync(AccessLease lease, bool canResume, CancellationToken cancellationToken)
    {
        using var timer = Deadline();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timer?.Token ?? default);
        try { return await AcquireAsync(lease, canResume, linked.Token).ConfigureAwait(false); }
        catch (Exception error)
        {
            await FailureAsync(lease.Context, error, timer, cancellationToken).ConfigureAwait(false);
            throw;
        }
    }

    private async ValueTask<BearerToken> AcquireAsync(AccessLease lease, bool canResume, CancellationToken ct)
    {
        var context = lease.Context;
        await ValidateAsync(lease, ct).ConfigureAwait(false);
        await LogAsync(context, AccessStage.TokenRequested, lease.Permit).ConfigureAwait(false);
        var version = _source.SignInVersion;
        BearerToken token;
        try { token = await _source.GetTokenForAsync(context.Account!.Id, ct).ConfigureAwait(false); }
        catch (Mofta7Exception ex) when (canResume && ex.Error == AuthError.InteractionRequired)
        {
            // One retry of acquisition before dispatch. No user operation is replayed.
            await _signIns.JoinAsync(context, version, ct).ConfigureAwait(false);
            await ValidateAsync(lease, ct).ConfigureAwait(false);
            token = await _source.GetTokenForAsync(context.Account!.Id, ct).ConfigureAwait(false);
        }
        await LogAsync(context, AccessStage.TokenAcquired, lease.Permit).ConfigureAwait(false);
        await ValidateAsync(lease, ct).ConfigureAwait(false);
        if (token.ExpiresOn <= _options.Clock.GetUtcNow()) throw new Mofta7Exception(AuthError.InvalidToken);
        return token;
    }

    internal async ValueTask ValidateAsync(AccessLease lease, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (lease.Permit != null) await lease.Permit.EnsureActiveAsync(ct).ConfigureAwait(false);
        await _source.EnsureAccountAsync(lease.Context.Account!.Id, ct).ConfigureAwait(false);
    }

    private CancellationTokenSource? Deadline() => _options.RequestTimeout is { } timeout ? new(timeout, _options.Clock) : null;

    internal ValueTask ReportAsync(AccessLease lease, Guid activityId, string? capability, AccessStage stage,
        AuthError? error) => _audit?.WriteAsync(new(_options.Clock.GetUtcNow(), stage, lease.Context,
            lease.Permit?.Decision, lease.Permit?.Reviewer, lease.Permit?.Grant?.Id, error,
            Capability: capability, ActivityId: activityId), CancellationToken.None) ?? default;

    private ValueTask LogAsync(AccessContext context, AccessStage stage, ApprovalPermit? permit = null, Mofta7Exception? failure = null) =>
        _audit?.WriteAsync(new(_options.Clock.GetUtcNow(), stage, context, permit?.Decision, permit?.Reviewer, permit?.Grant?.Id,
            failure?.Error, failure?.ProviderCode, failure?.CorrelationId), CancellationToken.None) ?? default;

    private async ValueTask FailureAsync(AccessContext context, Exception ex, CancellationTokenSource? timer, CancellationToken ct)
    {
        var timedOut = ex is OperationCanceledException && !ct.IsCancellationRequested && timer?.IsCancellationRequested == true;
        var failure = timedOut ? new Mofta7Exception(AuthError.Expired) : ex as Mofta7Exception;
        var stage = ex is OperationCanceledException && !timedOut ? AccessStage.Cancelled : AccessStage.Failed;
        await LogAsync(context, stage, failure: failure).ConfigureAwait(false);
        if (timedOut) throw failure!;
    }
}

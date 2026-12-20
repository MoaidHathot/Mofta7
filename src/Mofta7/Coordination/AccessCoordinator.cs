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
    public Task<AccessLease> AuthorizeAsync(AccessRequest request, CancellationToken cancellationToken = default) =>
        AdmitAsync(request, null, cancellationToken);

    /// <summary>Validate a provisional lease under the admission deadline. Throw on failure. The callback is never retried.
    /// Only publish the lease after this method returns successfully.</summary>
    public Task<AccessLease> AuthorizeAsync(AccessRequest request, Func<AccessLease, CancellationToken, Task> validate,
        CancellationToken cancellationToken) => AdmitAsync(request, validate ?? throw new ArgumentNullException(nameof(validate)), cancellationToken);

    private async Task<AccessLease> AdmitAsync(AccessRequest request, Func<AccessLease, CancellationToken, Task>? validate,
        CancellationToken cancellationToken)
    {
        using var timer = Deadline();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timer?.Token ?? default);
        var ct = linked.Token;
        var context = AccessContext.Create(request, _source) with { Created = _options.Clock.GetUtcNow() };
        AccessLease? lease = null;
        ApprovalPermit? permit = null;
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
            if (_approvals != null)
            {
                await LogAsync(context, AccessStage.Evaluating).ConfigureAwait(false);
                permit = await _approvals.ApproveAsync(context, ct).ConfigureAwait(false);
                await LogAsync(context, AccessStage.Approved, permit).ConfigureAwait(false);
            }

            lease = new(this, context, permit, cancellationToken);
            if (_options.VerifyAccount is { } verify)
            {
                await ValidateAsync(lease, ct).ConfigureAwait(false);
                var verified = await WithSignInAsync(lease, context, !initialSignIn,
                    (_, token) => verify(context.Account!, token), ct).ConfigureAwait(false);
                if (verified.Id != context.Account!.Id) throw new Mofta7Exception(AuthError.AccountChanged);
                await ValidateAsync(lease, ct).ConfigureAwait(false);
            }
            else if (_options.VerifyTokenOnAdmission)
                _ = await AcquireAsync(lease, context, !initialSignIn, _source.GetTokenForAsync, ct).ConfigureAwait(false);
            else await ValidateAsync(lease, ct).ConfigureAwait(false);
            if (validate != null)
            {
                await LogAsync(context, AccessStage.Validating, permit).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                await validate(lease, ct).WaitAsync(ct).ConfigureAwait(false);
                await ValidateAsync(lease, ct).ConfigureAwait(false);
            }
            await LogAsync(context, AccessStage.Ready, permit).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return lease;
        }
        catch (Exception error)
        {
            lease?.Dispose();
            await FailureAsync(context, permit, error, timer, cancellationToken).ConfigureAwait(false);
            throw;
        }
    }

    internal ValueTask<BearerToken> GetTokenAsync(AccessLease lease, bool canResume, CancellationToken cancellationToken) =>
        GetCredentialAsync(lease, null, canResume, _source.GetTokenForAsync, cancellationToken);

    internal async ValueTask<BearerToken> GetCredentialAsync(AccessLease lease, string? capability, bool canResume,
        Func<string, CancellationToken, ValueTask<BearerToken>> acquire, CancellationToken cancellationToken)
    {
        if (capability != null && !lease.Context.Capabilities.Contains(capability, StringComparer.Ordinal))
            throw new Mofta7Exception(AuthError.CapabilityDenied);
        var context = lease.Context with
        {
            ParentRequestId = lease.Context.RequestId,
            RequestId = Guid.NewGuid(),
            Created = _options.Clock.GetUtcNow(),
            Capability = capability
        };
        using var timer = Deadline();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timer?.Token ?? default);
        try { return await AcquireAsync(lease, context, canResume, acquire, linked.Token).ConfigureAwait(false); }
        catch (Exception error)
        {
            await FailureAsync(context, lease.Permit, error, timer, cancellationToken).ConfigureAwait(false);
            throw;
        }
    }

    private async ValueTask<BearerToken> AcquireAsync(AccessLease lease, AccessContext context, bool canResume,
        Func<string, CancellationToken, ValueTask<BearerToken>> acquire, CancellationToken ct)
    {
        await ValidateAsync(lease, ct).ConfigureAwait(false);
        await LogAsync(context, AccessStage.TokenRequested, lease.Permit).ConfigureAwait(false);
        var token = await WithSignInAsync(lease, context, canResume, acquire, ct).ConfigureAwait(false);
        if (token.AccountId != context.Account!.Id) throw new Mofta7Exception(AuthError.AccountChanged);
        if (token.ExpiresOn <= _options.Clock.GetUtcNow()) throw new Mofta7Exception(AuthError.InvalidToken);
        await LogAsync(context, AccessStage.TokenAcquired, lease.Permit).ConfigureAwait(false);
        await ValidateAsync(lease, ct).ConfigureAwait(false);
        if (token.ExpiresOn <= _options.Clock.GetUtcNow()) throw new Mofta7Exception(AuthError.InvalidToken);
        return token;
    }

    private async ValueTask<T> WithSignInAsync<T>(AccessLease lease, AccessContext context, bool canResume,
        Func<string, CancellationToken, ValueTask<T>> acquire, CancellationToken ct)
    {
        var version = _source.SignInVersion;
        try { return await acquire(context.Account!.Id, ct).AsTask().WaitAsync(ct).ConfigureAwait(false); }
        catch (Mofta7Exception ex) when (canResume && ex.Error == AuthError.InteractionRequired)
        {
            // One retry of acquisition before dispatch. No user operation is replayed.
            await _signIns.JoinAsync(context, version, ct).ConfigureAwait(false);
            await ValidateAsync(lease, ct).ConfigureAwait(false);
            return await acquire(context.Account!.Id, ct).AsTask().WaitAsync(ct).ConfigureAwait(false);
        }
    }

    internal async ValueTask ValidateAsync(AccessLease lease, CancellationToken ct)
    {
        lease.Lifetime.ThrowIfCancellationRequested();
        ct.ThrowIfCancellationRequested();
        if (lease.Permit != null) await lease.Permit.EnsureActiveAsync(ct).ConfigureAwait(false);
        await _source.EnsureAccountAsync(lease.Context.Account!.Id, ct).ConfigureAwait(false);
        lease.Lifetime.ThrowIfCancellationRequested();
    }

    private CancellationTokenSource? Deadline() => _options.RequestTimeout is { } timeout ? new(timeout, _options.Clock) : null;

    internal ValueTask ReportAsync(AccessLease lease, Guid activityId, string? capability, AccessStage stage,
        AuthError? error) => _audit?.WriteAsync(new(_options.Clock.GetUtcNow(), stage, lease.Context,
            lease.Permit?.Decision, lease.Permit?.Reviewer, lease.Permit?.Grant?.Id, error,
            Capability: capability, ActivityId: activityId)
        { GrantRequestId = lease.Permit?.Grant?.Context.RequestId }, CancellationToken.None) ?? default;

    private ValueTask LogAsync(AccessContext context, AccessStage stage, ApprovalPermit? permit = null, Mofta7Exception? failure = null) =>
        _audit?.WriteAsync(new(_options.Clock.GetUtcNow(), stage, context, permit?.Decision, permit?.Reviewer, permit?.Grant?.Id,
            failure?.Error, failure?.ProviderCode, failure?.CorrelationId, Capability: context.Capability)
        { GrantRequestId = permit?.Grant?.Context.RequestId }, CancellationToken.None) ?? default;

    private async ValueTask FailureAsync(AccessContext context, ApprovalPermit? permit, Exception ex,
        CancellationTokenSource? timer, CancellationToken ct)
    {
        var timedOut = ex is OperationCanceledException && !ct.IsCancellationRequested && timer?.IsCancellationRequested == true;
        var failure = timedOut ? new Mofta7Exception(AuthError.Expired) : ex as Mofta7Exception;
        var stage = ex is OperationCanceledException && !timedOut ? AccessStage.Cancelled : AccessStage.Failed;
        await LogAsync(context, stage, permit, failure).ConfigureAwait(false);
        if (timedOut) throw failure!;
    }
}

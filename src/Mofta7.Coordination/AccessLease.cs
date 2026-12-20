using Mofta7.Policies;

namespace Mofta7.Coordination;

/// <summary>Authorization for the lifetime of one host operation. Keep the lease and its tokens in the trusted host.</summary>
public sealed class AccessLease : IBearerSource, IDisposable
{
    private readonly AccessCoordinator _owner;
    private readonly CancellationTokenSource _stop;
    private readonly CancellationToken _lifetime;
    private int _disposed;

    internal AccessLease(AccessCoordinator owner, AccessContext context, ApprovalPermit? permit, CancellationToken lifetime)
    {
        _owner = owner;
        Context = context;
        Permit = permit;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        _lifetime = _stop.Token;
    }

    public TokenTarget Target => _owner.Target;
    public AccessContext Context { get; }
    public ApprovalPermit? Permit { get; }
    public CancellationToken Lifetime => _lifetime;

    public async ValueTask RequireAsync(string capability, CancellationToken cancellationToken = default)
    {
        if (!Context.Capabilities.Contains(capability, StringComparer.Ordinal))
            throw new Mofta7Exception(AuthError.CapabilityDenied);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetime, cancellationToken);
        try { await _owner.ValidateAsync(this, linked.Token).ConfigureAwait(false); }
        catch (Mofta7Exception) { Dispose(); throw; }
    }

    public ValueTask<BearerToken> GetTokenAsync(CancellationToken cancellationToken = default) =>
        GetTokenAsync(true, cancellationToken);

    /// <summary>For best-effort transport teardown. Apply all access checks, but never start a new interaction.</summary>
    public ValueTask<BearerToken> GetTokenSilentlyAsync(CancellationToken cancellationToken = default) =>
        GetTokenAsync(false, cancellationToken);

    private async ValueTask<BearerToken> GetTokenAsync(bool canResume, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetime, cancellationToken);
        try { return await _owner.GetTokenAsync(this, canResume, linked.Token).ConfigureAwait(false); }
        catch (Mofta7Exception ex) when (ex.Error is AuthError.AccountChanged or AuthError.Denied or AuthError.Revoked or AuthError.PolicyBlocked)
        { Dispose(); throw; }
    }

    /// <summary>Report a host-side discovery or invocation without recording any arguments or response content.</summary>
    public ValueTask ReportAsync(Guid activityId, AccessStage stage, string? capability = null, AuthError? error = null)
    {
        if (stage is not (AccessStage.Discovering or AccessStage.Discovered or AccessStage.Invoking or
            AccessStage.Succeeded or AccessStage.Failed or AccessStage.Cancelled))
            throw new ArgumentOutOfRangeException(nameof(stage));
        if (capability != null && !Context.Capabilities.Contains(capability, StringComparer.Ordinal))
            throw new Mofta7Exception(AuthError.CapabilityDenied);
        return _owner.ReportAsync(this, activityId, capability, stage, error);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _stop.Cancel();
            _stop.Dispose();
        }
    }
}

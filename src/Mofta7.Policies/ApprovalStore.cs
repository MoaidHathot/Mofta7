namespace Mofta7.Policies;

public sealed record ApprovalGrant(Guid Id, string Scope, AccessContext Context, string Reviewer,
    DateTimeOffset Created, DateTimeOffset? ExpiresAt, bool SessionOnly = false)
{
    public bool IsActive(DateTimeOffset now) => Created <= now && (ExpiresAt == null || ExpiresAt > now);
}

/// <summary>One current grant per scope. Replacing a grant must also retire its previous ID.</summary>
public interface IApprovalStore
{
    ValueTask<ApprovalGrant?> FindAsync(string scope, CancellationToken cancellationToken);
    /// <summary>Initial lookup with full attribution, allowing a trusted store to validate an earlier scope format.
    /// Live permits always recheck their exact current scope and grant ID via FindAsync.</summary>
    ValueTask<ApprovalGrant?> FindForReviewAsync(ApprovalChallenge challenge, CancellationToken cancellationToken) =>
        FindAsync(challenge.Scope, cancellationToken);
    ValueTask SaveAsync(ApprovalGrant grant, CancellationToken cancellationToken);
    ValueTask<bool> RevokeAsync(Guid id, CancellationToken cancellationToken);
    ValueTask<IReadOnlyList<ApprovalGrant>> ListAsync(CancellationToken cancellationToken);
}

public sealed class MemoryApprovalStore : IApprovalStore
{
    private readonly Dictionary<string, ApprovalGrant> _grants = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    public ValueTask<ApprovalGrant?> FindAsync(string scope, CancellationToken cancellationToken)
    {
        lock (_gate) return ValueTask.FromResult(_grants.GetValueOrDefault(scope));
    }

    public ValueTask SaveAsync(ApprovalGrant grant, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate) _grants[grant.Scope] = grant;
        return ValueTask.CompletedTask;
    }

    public ValueTask<bool> RevokeAsync(Guid id, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            var current = _grants.Values.FirstOrDefault(g => g.Id == id);
            return ValueTask.FromResult(current != null && _grants.Remove(current.Scope));
        }
    }

    public ValueTask<IReadOnlyList<ApprovalGrant>> ListAsync(CancellationToken cancellationToken)
    {
        lock (_gate) return ValueTask.FromResult<IReadOnlyList<ApprovalGrant>>([.. _grants.Values]);
    }
}

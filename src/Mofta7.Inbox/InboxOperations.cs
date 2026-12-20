using Mofta7.Coordination;
using Mofta7.Policies;

namespace Mofta7.Inbox;

/// <summary>Administrative surface for one operator domain, independent of how the operator authenticates.</summary>
public sealed class InboxOperations(AuthenticationInbox inbox, ApprovalGate approvals, IAuditLog? history = null,
    IAuditSink? audit = null, TimeProvider? clock = null)
{
    public AuthenticationInbox Inbox => inbox;
    public ValueTask<IReadOnlyList<ApprovalGrant>> GrantsAsync(CancellationToken ct = default) => approvals.ListAsync(ct);
    public ValueTask<IReadOnlyList<AuditRow>> HistoryAsync(long before = long.MaxValue, int limit = 50, CancellationToken ct = default) =>
        history?.ReadAsync(before, limit, ct) ?? ValueTask.FromResult<IReadOnlyList<AuditRow>>([]);

    public async ValueTask<bool> RevokeAsync(Guid grantId, string reviewer, CancellationToken ct = default)
    {
        Metadata.Required(reviewer);
        if (!await approvals.RevokeAsync(grantId, ct).ConfigureAwait(false)) return false;
        if ((audit ?? history) is { } sink)
            await sink.WriteAsync(new((clock ?? TimeProvider.System).GetUtcNow(), AccessStage.GrantRevoked,
                Reviewer: reviewer, GrantId: grantId), CancellationToken.None).ConfigureAwait(false);
        return true;
    }
}

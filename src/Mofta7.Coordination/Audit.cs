using Mofta7.Policies;

namespace Mofta7.Coordination;

public enum AccessStage
{
    Checking, AwaitingSignIn, SigningIn, SignedIn, Evaluating, AwaitingApproval, Reviewed, Approved,
    Ready, TokenRequested, TokenAcquired, Failed, Cancelled, Interrupted, GrantRevoked, ApprovalModeChanged,
    Discovering, Discovered, Invoking, Succeeded, Validating, Imported
}

/// <summary>Only trusted operation metadata belongs in the audit stream. No arguments, prompts, credentials or provider messages.</summary>
public sealed record AuditEvent(DateTimeOffset At, AccessStage Stage, AccessContext? Context = null,
    ApprovalDecision? Decision = null, string? Reviewer = null, Guid? GrantId = null,
    AuthError? Error = null, int? ProviderCode = null, Guid? CorrelationId = null, bool? AutoApprove = null,
    string? Capability = null, Guid? ActivityId = null)
{
    /// <summary>Ephemeral group ID, never an authorization scope.</summary>
    public Guid? GroupId { get; init; }
    public Guid? GrantRequestId { get; init; }
}

public interface IAuditSink
{
    ValueTask WriteAsync(AuditEvent entry, CancellationToken cancellationToken);
}

public sealed record AuditRow(long Sequence, AuditEvent Event);

public interface IAuditLog : IAuditSink
{
    ValueTask<IReadOnlyList<AuditRow>> ReadAsync(long before = long.MaxValue, int limit = 50, CancellationToken cancellationToken = default);
}

public sealed class MemoryAuditLog : IAuditLog
{
    private readonly int _capacity;
    private readonly Queue<AuditRow> _events = new();
    private readonly Lock _gate = new();
    private long _sequence;

    public MemoryAuditLog(int capacity = 1024)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _capacity = capacity;
    }

    public ValueTask WriteAsync(AuditEvent entry, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            _events.Enqueue(new(++_sequence, entry));
            if (_events.Count > _capacity) _events.Dequeue();
        }
        return ValueTask.CompletedTask;
    }

    public ValueTask<IReadOnlyList<AuditRow>> ReadAsync(long before = long.MaxValue, int limit = 50, CancellationToken cancellationToken = default)
    {
        lock (_gate) return ValueTask.FromResult<IReadOnlyList<AuditRow>>(
            [.. _events.Reverse().Where(r => r.Sequence < before).Take(Math.Clamp(limit, 1, 200))]);
    }
}

/// <summary>Writes to each sink in order. Sink failures propagate so a host can require a durable audit.</summary>
public sealed class CompositeAuditSink(params IAuditSink[] sinks) : IAuditSink
{
    public async ValueTask WriteAsync(AuditEvent entry, CancellationToken cancellationToken)
    {
        foreach (var sink in sinks) await sink.WriteAsync(entry, cancellationToken).ConfigureAwait(false);
    }
}

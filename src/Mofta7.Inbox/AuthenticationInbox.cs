using Mofta7.Coordination;
using Mofta7.Policies;

namespace Mofta7.Inbox;

public enum ChallengeKind { Approval, SignIn }
public enum InboxDecision { Deny, AllowOnce, Remember, SignIn }

public sealed record PendingRequest(Guid Id, DateTimeOffset Created, ChallengeKind Kind, AccessContext Context,
    RememberPolicy Remember, bool AllowsAutomatic);

/// <summary>Optional, one policy per operator domain. Null means manual review.</summary>
public interface IApprovalModeStore
{
    string? AutoApprovalReviewer { get; }
    void SetAutoApproval(bool enabled, string reviewer);
}

public sealed record InboxOptions
{
    /// <summary>Allow the operator to enable bulk allow-once for eligible requests. Disabled by default.</summary>
    public bool AllowAutoApproval { get; init; }
    public int Capacity { get; init; } = 1024;
    public TimeProvider Clock { get; init; } = TimeProvider.System;
}

/// <summary>Host-owned reviewer. Only trusted operators should be able to invoke its control methods.</summary>
public sealed class AuthenticationInbox : IApprovalReviewer, ISignInHandler, IDisposable
{
    private sealed record Waiter(PendingRequest Item, string GroupKey, CancellationToken Token)
    {
        public TaskCompletionSource<(InboxDecision Decision, string Reviewer, bool Automatic)> Reply { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, Waiter> _pending = [];
    private readonly InboxOptions _options;
    private readonly IApprovalModeStore? _mode;
    private readonly IAuditSink? _audit;
    private readonly INotificationSink[] _notifications;
    private string? _automatic;
    private bool _disposed;

    public AuthenticationInbox(InboxOptions? options = null, IApprovalModeStore? mode = null, IAuditSink? audit = null,
        IEnumerable<INotificationSink>? notifications = null)
    {
        _options = options ?? new();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(_options.Capacity);
        _mode = mode;
        _audit = audit;
        _notifications = notifications?.ToArray() ?? [];
        if (_options.AllowAutoApproval) _automatic = mode?.AutoApprovalReviewer;
    }

    public bool AllowsAutoApproval => _options.AllowAutoApproval;
    public bool AutoApprove { get { lock (_gate) return _automatic != null; } }
    public IReadOnlyList<PendingRequest> Pending
    {
        get { lock (_gate) return [.. _pending.Values.Where(Live).Select(w => w.Item).OrderBy(p => p.Created)]; }
    }

    private static bool Live(Waiter waiter) => !waiter.Token.IsCancellationRequested && !waiter.Reply.Task.IsCompleted;

    public async Task<ApprovalAnswer> ReviewAsync(ApprovalChallenge challenge, CancellationToken cancellationToken)
    {
        var item = new PendingRequest(Guid.NewGuid(), _options.Clock.GetUtcNow(), ChallengeKind.Approval,
            challenge.Context, challenge.Remember, challenge.AllowsAutomatic && AllowsAutoApproval);
        var reply = await WaitAsync(item, challenge.Scope, cancellationToken).ConfigureAwait(false);
        var decision = reply.Decision switch
        {
            InboxDecision.AllowOnce when reply.Automatic => ApprovalDecision.AutoApproved,
            InboxDecision.AllowOnce => ApprovalDecision.AllowOnce,
            InboxDecision.Remember => ApprovalDecision.Remember,
            _ => ApprovalDecision.Deny
        };
        await LogAsync(new(_options.Clock.GetUtcNow(), AccessStage.Reviewed, item.Context, decision, reply.Reviewer)).ConfigureAwait(false);
        return new(decision, reply.Reviewer);
    }

    public async Task<SignInAnswer> ConfirmAsync(AccessContext context, CancellationToken cancellationToken)
    {
        var item = new PendingRequest(Guid.NewGuid(), _options.Clock.GetUtcNow(), ChallengeKind.SignIn,
            context, RememberPolicy.Disabled, false);
        var reply = await WaitAsync(item, context.Binding, cancellationToken).ConfigureAwait(false);
        if (reply.Decision == InboxDecision.Deny)
            await LogAsync(new(_options.Clock.GetUtcNow(), AccessStage.Reviewed, context, ApprovalDecision.Deny, reply.Reviewer)).ConfigureAwait(false);
        return new(reply.Decision == InboxDecision.SignIn, reply.Reviewer);
    }

    private async Task<(InboxDecision Decision, string Reviewer, bool Automatic)> WaitAsync(
        PendingRequest item, string group, CancellationToken ct)
    {
        var w = new Waiter(item, group, ct);
        bool first;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ct.ThrowIfCancellationRequested();
            if (item.AllowsAutomatic && _automatic != null) return (InboxDecision.AllowOnce, _automatic, true);
            if (_pending.Values.Count(Live) >= _options.Capacity) throw new Mofta7Exception(AuthError.Denied);
            first = !_pending.Values.Any(p => p.Item.Kind == item.Kind && p.GroupKey == group && Live(p));
            _pending.Add(item.Id, w);
        }
        try
        {
            using var registration = ct.Register(() => w.Reply.TrySetCanceled(ct));
            if (item.Kind == ChallengeKind.Approval)
                await LogAsync(new(item.Created, AccessStage.AwaitingApproval, item.Context)).ConfigureAwait(false);
            if (first && Live(w))
                foreach (var sink in _notifications)
                    sink.TryNotify(new(item.Id, item.Kind, item.Created));
            return await w.Reply.Task.ConfigureAwait(false);
        }
        finally { lock (_gate) _pending.Remove(item.Id); }
    }

    /// <summary>A challenge ID is unique even when reauthentication occurs during the same operation.</summary>
    public bool Decide(Guid id, InboxDecision decision, string reviewer)
    {
        Metadata.Required(reviewer);
        lock (_gate)
        {
            if (!_pending.TryGetValue(id, out var w) || !Live(w)) return false;
            bool valid = decision switch
            {
                InboxDecision.Deny => true,
                InboxDecision.AllowOnce => w.Item.Kind == ChallengeKind.Approval,
                InboxDecision.SignIn => w.Item.Kind == ChallengeKind.SignIn,
                InboxDecision.Remember => w.Item.Remember.Kind != RetentionKind.Disabled &&
                    !(w.Item.Remember.ExpiresAt <= _options.Clock.GetUtcNow()),
                _ => false
            };
            return valid && w.Reply.TrySetResult((decision, reviewer, false));
        }
    }

    public async ValueTask SetAutoApproveAsync(bool enabled, string reviewer)
    {
        Metadata.Required(reviewer);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!AllowsAutoApproval) throw new Mofta7Exception(AuthError.Denied);
            if (enabled == (_automatic != null)) return;
            _mode?.SetAutoApproval(enabled, reviewer);
            _automatic = enabled ? reviewer : null;
            if (enabled)
                foreach (var waiter in _pending.Values.Where(w => Live(w) && w.Item.AllowsAutomatic))
                    waiter.Reply.TrySetResult((InboxDecision.AllowOnce, reviewer, true));
        }
        await LogAsync(new(_options.Clock.GetUtcNow(), AccessStage.ApprovalModeChanged, Reviewer: reviewer,
            AutoApprove: enabled)).ConfigureAwait(false);
    }

    private ValueTask LogAsync(AuditEvent entry) => _audit?.WriteAsync(entry, CancellationToken.None) ?? default;

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            foreach (var w in _pending.Values) w.Reply.TrySetCanceled();
            _pending.Clear();
        }
    }
}

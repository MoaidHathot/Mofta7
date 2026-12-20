using Mofta7.Coordination;
using Mofta7.Policies;

namespace Mofta7.Inbox;

public enum ChallengeKind { Approval, SignIn }
public enum InboxDecision { Deny, AllowOnce, Remember, SignIn }

public sealed record PendingRequest(Guid Id, DateTimeOffset Created, ChallengeKind Kind, AccessContext Context,
    RememberPolicy Remember, bool AllowsAutomatic)
{
    public Guid GroupId { get; init; }
    public string? SigningInBy { get; init; }
}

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
public sealed class AuthenticationInbox : IApprovalReviewer, IGroupedSignInHandler, IDisposable
{
    private sealed record Waiter(PendingRequest Item, string GroupKey, CancellationToken Token, SignInInteraction? Interaction)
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
        get
        {
            lock (_gate) return [.. _pending.Values.Where(Live)
                .Select(w => w.Item with { SigningInBy = w.Interaction?.Reviewer }).OrderBy(p => p.Created)];
        }
    }

    private static bool Live(Waiter waiter) => !waiter.Token.IsCancellationRequested && !waiter.Reply.Task.IsCompleted &&
        waiter.Interaction?.IsCompleted != true;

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
        // Non-participant calls are independent confirmations, even when targets share a binding.
        var reply = await WaitAsync(item, item.Id.ToString("N"), cancellationToken).ConfigureAwait(false);
        if (reply.Decision == InboxDecision.Deny)
            await LogAsync(new(_options.Clock.GetUtcNow(), AccessStage.Reviewed, context, ApprovalDecision.Deny, reply.Reviewer)).ConfigureAwait(false);
        return new(reply.Decision == InboxDecision.SignIn, reply.Reviewer);
    }

    async Task IGroupedSignInHandler.ParticipateAsync(AccessContext context, SignInInteraction interaction, CancellationToken ct)
    {
        var item = new PendingRequest(Guid.NewGuid(), _options.Clock.GetUtcNow(), ChallengeKind.SignIn,
            context, RememberPolicy.Disabled, false);
        var reply = await WaitAsync(item, interaction.Id.ToString("N"), ct, interaction).ConfigureAwait(false);
        if (reply.Decision != InboxDecision.Deny) return;
        await LogAsync(new(_options.Clock.GetUtcNow(), AccessStage.Reviewed, context, ApprovalDecision.Deny, reply.Reviewer)
        { GroupId = interaction.Id }).ConfigureAwait(false);
        throw new Mofta7Exception(AuthError.Denied);
    }

    private async Task<(InboxDecision Decision, string Reviewer, bool Automatic)> WaitAsync(
        PendingRequest item, string group, CancellationToken ct, SignInInteraction? interaction = null)
    {
        Waiter w;
        bool first;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ct.ThrowIfCancellationRequested();
            if (item.AllowsAutomatic && _automatic != null) return (InboxDecision.AllowOnce, _automatic, true);
            if (_pending.Values.Count(Live) >= _options.Capacity) throw new Mofta7Exception(AuthError.Denied);
            var peer = _pending.Values.FirstOrDefault(p => p.Item.Kind == item.Kind && p.GroupKey == group && Live(p));
            first = peer == null && interaction?.Reviewer == null;
            item = item with { GroupId = interaction?.Id ?? peer?.Item.GroupId ?? Guid.NewGuid() };
            w = new(item, group, ct, interaction);
            _pending.Add(item.Id, w);
        }
        try
        {
            using var registration = ct.Register(() => w.Reply.TrySetCanceled(ct));
            if (item.Kind == ChallengeKind.Approval)
                await LogAsync(new(item.Created, AccessStage.AwaitingApproval, item.Context) { GroupId = item.GroupId }).ConfigureAwait(false);
            if (first && Live(w))
                foreach (var sink in _notifications)
                    sink.TryNotify(new(item.Id, item.Kind, item.Created));
            if (interaction == null) return await w.Reply.Task.ConfigureAwait(false);
            await Task.WhenAny(w.Reply.Task, interaction.Started).ConfigureAwait(false);
            if (w.Reply.Task.IsCompleted) return await w.Reply.Task.ConfigureAwait(false);
            await interaction.Started.ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            await LogAsync(new(_options.Clock.GetUtcNow(), AccessStage.SigningIn, item.Context, Reviewer: interaction.Reviewer)
            { GroupId = item.GroupId }).ConfigureAwait(false);
            await Task.WhenAny(w.Reply.Task, interaction.Completion).ConfigureAwait(false);
            if (w.Reply.Task.IsCompleted) return await w.Reply.Task.ConfigureAwait(false);
            var answer = await interaction.Completion.ConfigureAwait(false);
            return (InboxDecision.SignIn, answer.Reviewer, false);
        }
        finally { lock (_gate) _pending.Remove(item.Id); }
    }

    /// <summary>A challenge ID is unique even when reauthentication occurs during the same operation.</summary>
    public bool Decide(Guid id, InboxDecision decision, string reviewer) =>
        TryDecide(id, decision, reviewer, default, out _);

    /// <summary>Accept a decision and optionally follow the provider interaction. Only tracked sign-in has a completion task.</summary>
    public bool TryDecide(Guid id, InboxDecision decision, string reviewer, CancellationToken interactionCancellation,
        out Task<SignInAnswer>? completion)
    {
        completion = null;
        Metadata.Required(reviewer);
        lock (_gate)
        {
            if (!_pending.TryGetValue(id, out var w) || !Live(w)) return false;
            if (w.Interaction is { } interaction)
            {
                if (interaction.Reviewer != null) return false;
                if (decision == InboxDecision.SignIn)
                {
                    if (!interaction.TryStart(reviewer, interactionCancellation)) return false;
                    completion = interaction.Completion;
                    return true;
                }
            }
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

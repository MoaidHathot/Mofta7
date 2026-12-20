using Mofta7.Policies;

namespace Mofta7.Coordination;

public sealed record SignInAnswer(bool Approved, string Reviewer);

/// <summary>Explicit, user-directed consent to start provider interaction, independent of an application's access policy.</summary>
public interface ISignInHandler
{
    Task<SignInAnswer> ConfirmAsync(AccessContext context, CancellationToken cancellationToken);
}

/// <summary>Optional per-participant projection for a host that needs to see every caller during shared sign-in.
/// Deny a single member by throwing Denied. An accepted member must await the shared Completion.</summary>
public interface IGroupedSignInHandler : ISignInHandler
{
    Task ParticipateAsync(AccessContext context, SignInInteraction interaction, CancellationToken cancellationToken);
}

/// <summary>A single operator challenge shared by all participating requests. Only the coordinator can create it.</summary>
public sealed class SignInInteraction
{
    private readonly TaskCompletionSource<(string Reviewer, CancellationToken Operator)> _start =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _stop = new();
    private readonly Lazy<Task<SignInAnswer>> _work;

    internal SignInInteraction(Func<SignInInteraction, CancellationToken, Task<SignInAnswer>> start) =>
        _work = new(() => start(this, _stop.Token));

    internal int Count;
    internal Task<(string Reviewer, CancellationToken Operator)> Confirmation => _start.Task;
    public Guid Id { get; } = Guid.NewGuid();
    public string? Reviewer => _start.Task.IsCompletedSuccessfully ? _start.Task.Result.Reviewer : null;
    public Task Started => _start.Task;
    public Task<SignInAnswer> Completion => _work.Value;
    public bool IsCompleted => _work.IsValueCreated && _work.Value.IsCompleted;

    /// <summary>Only call for an explicit sign-in decision. The operator may cancel the provider interaction.</summary>
    public bool TryStart(string reviewer, CancellationToken cancellationToken = default) =>
        !cancellationToken.IsCancellationRequested && _start.TrySetResult((Metadata.Required(reviewer), cancellationToken));

    internal void Retire()
    {
        _start.TrySetCanceled();
        _stop.Cancel();
        _stop.Dispose();
    }
}

public sealed class DelegateSignInHandler(Func<AccessContext, CancellationToken, Task<SignInAnswer>> confirm) : ISignInHandler
{
    public Task<SignInAnswer> ConfirmAsync(AccessContext context, CancellationToken cancellationToken) =>
        confirm(context, cancellationToken);
}

public sealed record CoordinationOptions
{
    public bool GroupSignIns { get; init; } = true;
    /// <summary>With an IGroupedSignInHandler, expose one live member per request for the entire shared interaction.</summary>
    public bool TrackSignInParticipants { get; init; }
    public bool VerifyTokenOnAdmission { get; init; } = true;
    /// <summary>Alternative preflight for a host that owns a transport credential and can only verify the account.
    /// Return the account actually verified. May be retried once on InteractionRequired, before validation.</summary>
    public Func<Account, CancellationToken, ValueTask<Account>>? VerifyAccount { get; init; }
    /// <summary>Limit per admission or token acquisition; null uses the caller's cancellation token alone.</summary>
    public TimeSpan? RequestTimeout { get; init; }
    /// <summary>Limit for an interactive provider flow after the operator has confirmed.</summary>
    public TimeSpan? InteractionTimeout { get; init; }
    public TimeProvider Clock { get; init; } = TimeProvider.System;
}

/// <summary>One flight per coordinator. Each caller can stop waiting without cancelling other callers.</summary>
internal sealed class SignIns(TokenSource source, ISignInHandler? handler, CoordinationOptions options, IAuditSink? audit)
{
    private readonly Lock _gate = new();
    private readonly IGroupedSignInHandler? _participants = options.TrackSignInParticipants ? handler as IGroupedSignInHandler : null;
    private SignInInteraction? _active;

    public async Task JoinAsync(AccessContext context, long version, CancellationToken ct)
    {
        if (handler == null || !source.SupportsSignIn) throw new Mofta7Exception(AuthError.InteractionRequired);
        ct.ThrowIfCancellationRequested();
        SignInInteraction flight;
        lock (_gate)
        {
            if (options.GroupSignIns && source.SignInVersion != version) return;
            flight = options.GroupSignIns && _active is { IsCompleted: false } current
                ? current : new((interaction, stop) => RunAsync(context, interaction, stop));
            if (options.GroupSignIns) _active = flight;
            flight.Count++;
        }
        try
        {
            await LogAsync(AccessStage.AwaitingSignIn, context, flight.Id).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (_participants != null)
            {
                // Start listening before publishing the member to its reviewer, outside both locks.
                _ = flight.Completion;
                await _participants.ParticipateAsync(context, flight, ct).WaitAsync(ct).ConfigureAwait(false);
            }
            var answer = await flight.Completion.WaitAsync(ct).ConfigureAwait(false);
            await LogAsync(AccessStage.SignedIn, context, flight.Id, answer.Reviewer).ConfigureAwait(false);
        }
        finally
        {
            bool last;
            lock (_gate)
            {
                last = --flight.Count == 0;
                if (_active == flight && (last || flight.IsCompleted)) _active = null;
            }
            if (last) flight.Retire();
        }
    }

    private async Task<SignInAnswer> RunAsync(AccessContext context, SignInInteraction interaction, CancellationToken stop)
    {
        SignInAnswer answer;
        CancellationToken operatorToken = default;
        if (_participants != null)
        {
            var confirmation = await interaction.Confirmation.WaitAsync(stop).ConfigureAwait(false);
            answer = new(true, confirmation.Reviewer);
            operatorToken = confirmation.Operator;
        }
        else
        {
            answer = await handler!.ConfirmAsync(context, stop).WaitAsync(stop).ConfigureAwait(false);
            if (!answer.Approved) throw new Mofta7Exception(AuthError.Denied);
            await LogAsync(AccessStage.SigningIn, context, interaction.Id, Metadata.Required(answer.Reviewer)).ConfigureAwait(false);
        }
        stop.ThrowIfCancellationRequested();
        using var timer = options.InteractionTimeout is { } limit ? new CancellationTokenSource(limit, options.Clock) : null;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stop, operatorToken, timer?.Token ?? default);
        // A provider may take time to close its browser. Retire the challenge on the operator's
        // deadline; TokenSource still serializes the provider until the cancelled call unwinds.
        try { await source.SignInAsync(linked.Token).AsTask().WaitAsync(linked.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested && timer?.IsCancellationRequested == true)
        { throw new Mofta7Exception(AuthError.Expired); }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested)
        { throw new Mofta7Exception(AuthError.InteractionCancelled); }
        return answer;
    }

    private ValueTask LogAsync(AccessStage stage, AccessContext context, Guid group, string? reviewer = null) =>
        audit?.WriteAsync(new(options.Clock.GetUtcNow(), stage, context, Reviewer: reviewer)
        { GroupId = group }, CancellationToken.None) ?? default;
}

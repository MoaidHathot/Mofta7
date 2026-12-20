using Mofta7.Policies;

namespace Mofta7.Coordination;

public sealed record SignInAnswer(bool Approved, string Reviewer);

/// <summary>Explicit, user-directed consent to start provider interaction, independent of an application's access policy.</summary>
public interface ISignInHandler
{
    Task<SignInAnswer> ConfirmAsync(AccessContext context, CancellationToken cancellationToken);
}

public sealed class DelegateSignInHandler(Func<AccessContext, CancellationToken, Task<SignInAnswer>> confirm) : ISignInHandler
{
    public Task<SignInAnswer> ConfirmAsync(AccessContext context, CancellationToken cancellationToken) =>
        confirm(context, cancellationToken);
}

public sealed record CoordinationOptions
{
    public bool GroupSignIns { get; init; } = true;
    public bool VerifyTokenOnAdmission { get; init; } = true;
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
    private Flight? _active;

    private sealed class Flight : IDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly Lazy<Task<SignInAnswer>> _work;
        public Flight(Func<CancellationToken, Task<SignInAnswer>> start) => _work = new(() => start(_stop.Token));
        public int Count;
        public Task<SignInAnswer> Work => _work.Value;
        public bool IsCompleted => _work.IsValueCreated && _work.Value.IsCompleted;
        public void Dispose()
        {
            _stop.Cancel();
            _stop.Dispose();
        }
    }

    public async Task JoinAsync(AccessContext context, long version, CancellationToken ct)
    {
        if (handler == null || !source.SupportsSignIn) throw new Mofta7Exception(AuthError.InteractionRequired);
        ct.ThrowIfCancellationRequested();
        Flight flight;
        lock (_gate)
        {
            if (options.GroupSignIns && source.SignInVersion != version) return;
            flight = options.GroupSignIns && _active is { IsCompleted: false } current
                ? current : new(stop => RunAsync(context, stop));
            if (options.GroupSignIns) _active = flight;
            flight.Count++;
        }
        try
        {
            await LogAsync(AccessStage.AwaitingSignIn, context).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var answer = await flight.Work.WaitAsync(ct).ConfigureAwait(false);
            await LogAsync(AccessStage.SignedIn, context, answer.Reviewer).ConfigureAwait(false);
        }
        finally
        {
            bool last;
            lock (_gate)
            {
                last = --flight.Count == 0;
                if (_active == flight && (last || flight.IsCompleted)) _active = null;
            }
            if (last) flight.Dispose();
        }
    }

    private async Task<SignInAnswer> RunAsync(AccessContext context, CancellationToken stop)
    {
        var answer = await handler!.ConfirmAsync(context, stop).WaitAsync(stop).ConfigureAwait(false);
        if (!answer.Approved) throw new Mofta7Exception(AuthError.Denied);
        stop.ThrowIfCancellationRequested();
        await LogAsync(AccessStage.SigningIn, context, Metadata.Required(answer.Reviewer)).ConfigureAwait(false);
        using var timer = options.InteractionTimeout is { } limit ? new CancellationTokenSource(limit, options.Clock) : null;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stop, timer?.Token ?? default);
        try { await source.SignInAsync(linked.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested && timer?.IsCancellationRequested == true)
        { throw new Mofta7Exception(AuthError.Expired); }
        return answer;
    }

    private ValueTask LogAsync(AccessStage stage, AccessContext context, string? reviewer = null) =>
        audit?.WriteAsync(new(options.Clock.GetUtcNow(), stage, context, Reviewer: reviewer), CancellationToken.None) ?? default;
}

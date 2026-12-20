namespace Mofta7.Policies;

/// <summary>RequireExplicit bypasses saved rules and operator auto-approve mode. Review allows those opt-in conveniences.</summary>
public enum ApprovalRequirement { Deny, Allow, Review, RequireExplicit }

public interface IApprovalPolicy
{
    ValueTask<ApprovalRequirement> EvaluateAsync(AccessContext context, CancellationToken cancellationToken);
}

public static class ApprovalPolicy
{
    public static IApprovalPolicy Manual { get; } = Decide(_ => ApprovalRequirement.Review);
    public static IApprovalPolicy EveryTime { get; } = Decide(_ => ApprovalRequirement.RequireExplicit);
    public static IApprovalPolicy Automatic { get; } = Decide(_ => ApprovalRequirement.Allow);
    public static IApprovalPolicy Deny { get; } = Decide(_ => ApprovalRequirement.Deny);

    public static IApprovalPolicy Decide(Func<AccessContext, ApprovalRequirement> decide) => new Decision(decide);

    /// <summary>Combines independent constraints. Deny wins; every policy must allow for automatic access.</summary>
    public static IApprovalPolicy All(params IApprovalPolicy[] policies) => policies.Length > 0
        ? new Combined([.. policies]) : throw new ArgumentException("At least one policy is required.", nameof(policies));

    private sealed class Decision(Func<AccessContext, ApprovalRequirement> decide) : IApprovalPolicy
    {
        public ValueTask<ApprovalRequirement> EvaluateAsync(AccessContext context, CancellationToken cancellationToken) =>
            ValueTask.FromResult(decide(context));
    }

    private sealed class Combined(IApprovalPolicy[] policies) : IApprovalPolicy
    {
        public async ValueTask<ApprovalRequirement> EvaluateAsync(AccessContext context, CancellationToken cancellationToken)
        {
            var requirement = ApprovalRequirement.Allow;
            foreach (var policy in policies)
            {
                var next = await policy.EvaluateAsync(context, cancellationToken).ConfigureAwait(false);
                if (!Enum.IsDefined(next) || next == ApprovalRequirement.Deny) return ApprovalRequirement.Deny;
                if (next > requirement) requirement = next;
            }
            return requirement;
        }
    }
}

public enum RetentionKind { Disabled, Session, Duration, Absolute, UntilRevoked }

/// <summary>Lifetime of a remembered authorization, independent of provider token expiry.</summary>
public sealed record RememberPolicy
{
    private RememberPolicy(RetentionKind kind, TimeSpan? duration = null, DateTimeOffset? until = null) =>
        (Kind, Duration, ExpiresAt) = (kind, duration, until);

    public RetentionKind Kind { get; }
    public TimeSpan? Duration { get; }
    public DateTimeOffset? ExpiresAt { get; }
    public static RememberPolicy Disabled { get; } = new(RetentionKind.Disabled);
    public static RememberPolicy Session { get; } = new(RetentionKind.Session);
    public static RememberPolicy UntilRevoked { get; } = new(RetentionKind.UntilRevoked);
    public static RememberPolicy Until(DateTimeOffset expiresAt) => new(RetentionKind.Absolute, until: expiresAt.ToUniversalTime());
    public static RememberPolicy For(TimeSpan duration) => duration > TimeSpan.Zero
        ? new(RetentionKind.Duration, duration) : throw new ArgumentOutOfRangeException(nameof(duration));
}

public sealed record ApprovalChallenge(AccessContext Context, string Scope, RememberPolicy Remember, bool AllowsAutomatic);
public enum ApprovalDecision { Deny, AllowOnce, Remember, AutoApproved, SavedGrant }
public sealed record ApprovalAnswer(ApprovalDecision Decision, string Reviewer);

public interface IApprovalReviewer
{
    /// <summary>Only accept trusted decisions. On cancellation promptly retire unanswered prompts and throw with the supplied token.
    /// If a decision has already been accepted, return it even when another operation has just saved a matching rule.</summary>
    Task<ApprovalAnswer> ReviewAsync(ApprovalChallenge challenge, CancellationToken cancellationToken);
}

public sealed class DelegateReviewer(Func<ApprovalChallenge, CancellationToken, Task<ApprovalAnswer>> review) : IApprovalReviewer
{
    public Task<ApprovalAnswer> ReviewAsync(ApprovalChallenge challenge, CancellationToken cancellationToken) =>
        review(challenge, cancellationToken);
}

public sealed record ApprovalOptions
{
    public IApprovalPolicy Policy { get; init; } = ApprovalPolicy.Manual;
    public RememberPolicy Remember { get; init; } = RememberPolicy.Disabled;
    public Func<AccessContext, RememberPolicy>? SelectLifetime { get; init; }
    /// <summary>Operation-specific portion of the scope. Application, initiator, provider, resource, account and capabilities stay pinned.</summary>
    public Func<AccessContext, string> Scope { get; init; } = c => Metadata.Fingerprint(c.Action, c.Purpose, c.Revision);
}

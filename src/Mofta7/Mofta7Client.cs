using Mofta7.Coordination;
using Mofta7.Policies;

namespace Mofta7;

/// <summary>Named, fixed targets owned by a trusted host. Use Access for policy-aware operations.</summary>
public sealed class Mofta7Client
{
    private readonly Dictionary<string, (TokenSource Tokens, AccessCoordinator Access)> _targets = new(StringComparer.Ordinal);

    internal Mofta7Client(IEnumerable<IAuthenticationProvider> providers, ITokenCache? cache, TimeSpan? refreshBefore,
        ApprovalGate? approvals, ISignInHandler? signIn, IAuditSink? audit, CoordinationOptions options)
    {
        foreach (var provider in providers)
        {
            var source = new TokenSource(provider, cache, refreshBefore, options.Clock);
            _targets.Add(source.Target.Name, (source, new(source, approvals, signIn, audit, options)));
        }
        if (_targets.Count == 0) throw new InvalidOperationException("Register a Mofta7 provider first.");
    }

    public IEnumerable<string> Names => _targets.Keys;
    /// <summary>Raw authentication only. Never expose to callers that should be subject to approvals.</summary>
    public TokenSource Tokens(string? name = null) => Select(name).Tokens;
    public AccessCoordinator Access(string? name = null) => Select(name).Access;

    private (TokenSource Tokens, AccessCoordinator Access) Select(string? name) => name != null ? _targets[name] :
        _targets.Count == 1 ? _targets.Values.Single() : throw new InvalidOperationException("Specify a target name.");
}

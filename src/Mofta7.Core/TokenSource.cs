using System.Collections.Concurrent;

namespace Mofta7;

/// <summary>Optional access-token cache. Never put tokens in a grant or audit store.</summary>
public interface ITokenCache
{
    ValueTask<BearerToken?> ReadAsync(string key, CancellationToken cancellationToken);
    ValueTask WriteAsync(string key, BearerToken token, CancellationToken cancellationToken);
    ValueTask RemoveAsync(string key, CancellationToken cancellationToken);
}

public sealed class MemoryTokenCache : ITokenCache
{
    private readonly ConcurrentDictionary<string, BearerToken> _tokens = new(StringComparer.Ordinal);

    public ValueTask<BearerToken?> ReadAsync(string key, CancellationToken cancellationToken) =>
        ValueTask.FromResult(_tokens.GetValueOrDefault(key));

    public ValueTask WriteAsync(string key, BearerToken token, CancellationToken cancellationToken)
    {
        _tokens[key] = token;
        return ValueTask.CompletedTask;
    }

    public ValueTask RemoveAsync(string key, CancellationToken cancellationToken)
    {
        _tokens.TryRemove(key, out _);
        return ValueTask.CompletedTask;
    }
}

/// <summary>Reuse one instance per trusted identity configuration and target. The default delegates every silent call to the provider.</summary>
public sealed class TokenSource : IBearerSource
{
    private readonly IAuthenticationProvider _provider;
    private readonly ITokenCache? _cache;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _refreshBefore;
    private readonly SemaphoreSlim _serial = new(1, 1);
    private long _signInVersion;

    public TokenSource(IAuthenticationProvider provider, ITokenCache? cache = null,
        TimeSpan? refreshBefore = null, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(provider);
        _provider = provider;
        _cache = cache;
        _clock = clock ?? TimeProvider.System;
        _refreshBefore = refreshBefore ?? TimeSpan.FromMinutes(2);
        ArgumentOutOfRangeException.ThrowIfLessThan(_refreshBefore, TimeSpan.Zero);
        Target = provider.Target;
        Binding = Metadata.Fingerprint("mofta7:v1", Metadata.Required(provider.Partition), Target.Name,
            Target.Endpoint.AbsoluteUri, Target.Scopes);
    }

    public TokenTarget Target { get; }
    public string Binding { get; }
    public bool SupportsSignIn => _provider is IInteractiveProvider;
    public long SignInVersion => Interlocked.Read(ref _signInVersion);

    public ValueTask<Account?> GetAccountAsync(CancellationToken cancellationToken = default) =>
        _provider.GetAccountAsync(cancellationToken);

    /// <summary>Explicitly start provider interaction. A failed/cancelled sign-in must not change the provider's selected account.</summary>
    public async ValueTask<Account> SignInAsync(CancellationToken cancellationToken = default)
    {
        if (_provider is not IInteractiveProvider interactive) throw new Mofta7Exception(AuthError.InteractionUnavailable);
        await _serial.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var previous = await GetAccountAsync(cancellationToken).ConfigureAwait(false);
            if (_cache != null && previous != null)
                await _cache.RemoveAsync(CacheKey(previous.Id), cancellationToken).ConfigureAwait(false);
            var selected = await interactive.SignInAsync(cancellationToken).ConfigureAwait(false);
            if (_cache != null) await _cache.RemoveAsync(CacheKey(selected.Id), CancellationToken.None).ConfigureAwait(false);
            await EnsureAccountAsync(selected.Id, cancellationToken).ConfigureAwait(false);
            Interlocked.Increment(ref _signInVersion);
            return selected;
        }
        finally { _serial.Release(); }
    }

    public ValueTask<BearerToken> GetTokenAsync(CancellationToken cancellationToken = default) =>
        AcquireAsync(null, cancellationToken);

    public ValueTask<BearerToken> GetTokenForAsync(string accountId, CancellationToken cancellationToken = default) =>
        AcquireAsync(Metadata.Required(accountId), cancellationToken);

    public async ValueTask EnsureAccountAsync(string accountId, CancellationToken cancellationToken = default)
    {
        if ((await GetAccountAsync(cancellationToken).ConfigureAwait(false))?.Id != Metadata.Required(accountId))
            throw new Mofta7Exception(AuthError.AccountChanged);
        cancellationToken.ThrowIfCancellationRequested();
    }

    public async ValueTask EvictAsync(string accountId, CancellationToken cancellationToken = default)
    {
        if (_cache == null) return;
        await _serial.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { await _cache.RemoveAsync(CacheKey(accountId), cancellationToken).ConfigureAwait(false); }
        finally { _serial.Release(); }
    }

    private string CacheKey(string accountId) => Metadata.Fingerprint(Binding, accountId);

    private async ValueTask<BearerToken> AcquireAsync(string? expected, CancellationToken ct)
    {
        await _serial.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var account = await GetAccountAsync(ct).ConfigureAwait(false) ?? throw new Mofta7Exception(AuthError.InteractionRequired);
            if (expected != null && expected != account.Id) throw new Mofta7Exception(AuthError.AccountChanged);
            string key = CacheKey(account.Id);
            var token = _cache == null ? null : await _cache.ReadAsync(key, ct).ConfigureAwait(false);
            if (token == null || token.ExpiresOn - _clock.GetUtcNow() <= _refreshBefore)
            {
                token = await _provider.AcquireSilentAsync(account, ct).ConfigureAwait(false);
                await EnsureAccountAsync(account.Id, ct).ConfigureAwait(false);
                Validate(token, account);
                if (_cache != null) await _cache.WriteAsync(key, token, ct).ConfigureAwait(false);
            }
            await EnsureAccountAsync(account.Id, ct).ConfigureAwait(false);
            Validate(token, account);
            return token;
        }
        finally { _serial.Release(); }
    }

    private void Validate(BearerToken token, Account account)
    {
        if (token.AccountId != account.Id) throw new Mofta7Exception(AuthError.AccountChanged);
        if (token.ExpiresOn <= _clock.GetUtcNow()) throw new Mofta7Exception(AuthError.InvalidToken);
    }
}

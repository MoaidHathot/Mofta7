using Duende.IdentityModel.Client;

namespace Mofta7.OAuth;

/// <summary>OAuth 2.0 confidential client. The host supplies secrets on demand via its secret manager.</summary>
public sealed class ClientCredentialsProvider : IAuthenticationProvider, IDisposable
{
    private readonly HttpClient _http;
    private readonly Uri _tokenEndpoint;
    private readonly Func<CancellationToken, ValueTask<string>> _secret;
    private readonly Account _client;
    private readonly TimeProvider _clock;

    public ClientCredentialsProvider(TokenTarget target, Uri tokenEndpoint, string clientId,
        Func<CancellationToken, ValueTask<string>> secret, string application, TimeProvider? clock = null)
        : this(target, tokenEndpoint, clientId, secret, application,
            new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5) }, clock)
    { }

    internal ClientCredentialsProvider(TokenTarget target, Uri tokenEndpoint, string clientId,
        Func<CancellationToken, ValueTask<string>> secret, string application, HttpMessageHandler handler, TimeProvider? clock = null)
    {
        if (!tokenEndpoint.IsAbsoluteUri || tokenEndpoint.Scheme != Uri.UriSchemeHttps || tokenEndpoint.UserInfo.Length != 0 ||
            tokenEndpoint.Fragment.Length != 0 || tokenEndpoint.Query.Length != 0)
            throw new ArgumentException("Provide a trusted HTTPS token endpoint.", nameof(tokenEndpoint));
        Target = target;
        _client = new(clientId);
        _secret = secret ?? throw new ArgumentNullException(nameof(secret));
        _tokenEndpoint = tokenEndpoint;
        _clock = clock ?? TimeProvider.System;
        Partition = Metadata.Fingerprint("client_credentials", Metadata.Required(application), tokenEndpoint.AbsoluteUri, clientId);
        _http = new HttpClient(handler);
    }

    public TokenTarget Target { get; }
    public string Partition { get; }
    public ValueTask<Account?> GetAccountAsync(CancellationToken cancellationToken) => ValueTask.FromResult<Account?>(_client);

    public async ValueTask<BearerToken> AcquireSilentAsync(Account account, CancellationToken cancellationToken)
    {
        if (account.Id != _client.Id) throw new Mofta7Exception(AuthError.AccountChanged);
        var secret = await _secret(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrEmpty(secret)) throw new Mofta7Exception(AuthError.AuthenticationFailed);
        var now = _clock.GetUtcNow();
        using var request = new ClientCredentialsTokenRequest
        {
            Address = _tokenEndpoint.AbsoluteUri,
            ClientId = _client.Id,
            ClientSecret = secret,
            Scope = string.Join(' ', Target.Scopes)
        };
        using var response = await _http.RequestClientCredentialsTokenAsync(request, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (response.IsError || string.IsNullOrWhiteSpace(response.AccessToken) || response.ExpiresIn <= 0 ||
            (response.Scope != null && !Target.Scopes.ToHashSet(StringComparer.Ordinal).SetEquals(
                response.Scope.Split(' ', StringSplitOptions.RemoveEmptyEntries))) ||
            !string.Equals(response.TokenType, "Bearer", StringComparison.OrdinalIgnoreCase))
            throw new Mofta7Exception(AuthError.AuthenticationFailed);
        return new(response.AccessToken, now.AddSeconds(response.ExpiresIn), account.Id);
    }

    public void Dispose() => _http.Dispose();
}

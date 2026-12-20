using System.Net.Http.Headers;

namespace Mofta7.Http;

/// <summary>
/// Attach a token only to the configured HTTPS endpoint. No redirects, cookies, default credentials or application retries.
/// The source and the handler are host-side infrastructure, never agent-supplied.
/// </summary>
public sealed class BearerHandler : HttpMessageHandler
{
    private readonly IBearerSource _source;
    private readonly HttpMessageInvoker _transport;
    private readonly Func<HttpRequestMessage, bool>? _allow;
    private readonly bool _allowQuery;

    public BearerHandler(IBearerSource source, Func<HttpRequestMessage, bool>? allowRequest = null, bool allowQuery = false)
        : this(source, new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        }, allowRequest, allowQuery)
    { }

    internal BearerHandler(IBearerSource source, HttpMessageHandler transport,
        Func<HttpRequestMessage, bool>? allowRequest = null, bool allowQuery = false)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _transport = new(transport);
        _allow = allowRequest;
        _allowQuery = allowQuery;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Validate(request);
        if (_allow?.Invoke(request) == false) throw new Mofta7Exception(AuthError.CapabilityDenied);
        var token = await _source.GetTokenAsync(cancellationToken).ConfigureAwait(false);
        Validate(request);
        cancellationToken.ThrowIfCancellationRequested();
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Reveal());
        try { return await _transport.SendAsync(request, cancellationToken).ConfigureAwait(false); }
        finally { request.Headers.Authorization = null; }
    }

    private void Validate(HttpRequestMessage request)
    {
        if (request.RequestUri is not { IsAbsoluteUri: true } uri ||
            !string.Equals(uri.GetLeftPart(UriPartial.Path), _source.Target.Endpoint.AbsoluteUri, StringComparison.Ordinal) ||
            uri.Fragment.Length != 0 || (!_allowQuery && uri.Query.Length != 0) || uri.UserInfo.Length != 0 ||
            request.Headers.Contains("Host") || request.Headers.Contains("Authorization") || request.Method == HttpMethod.Connect)
            throw new Mofta7Exception(AuthError.TargetMismatch);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _transport.Dispose();
        base.Dispose(disposing);
    }
}

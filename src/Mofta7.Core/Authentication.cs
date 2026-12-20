using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;

namespace Mofta7;

/// <summary>A fixed resource selected by the host. Scope comparisons are ordinal and order independent.</summary>
public sealed class TokenTarget
{
    public TokenTarget(string name, Uri endpoint, IEnumerable<string> scopes)
    {
        Name = Metadata.Required(name);
        ArgumentNullException.ThrowIfNull(endpoint);
        if (!endpoint.IsAbsoluteUri || endpoint.Scheme != Uri.UriSchemeHttps || endpoint.UserInfo.Length != 0 ||
            endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0 || endpoint.Port <= 0)
            throw new ArgumentException("Use a fixed HTTPS endpoint without user info, query or fragment.", nameof(endpoint));
        Endpoint = endpoint;
        Scopes = [.. scopes.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
        if (Scopes.Any(s => string.IsNullOrWhiteSpace(s) || s.Any(c => c is < '!' or > '~' or '"' or '\\')))
            throw new ArgumentException("Expected individual OAuth scope names.", nameof(scopes));
    }

    public string Name { get; }
    public Uri Endpoint { get; }
    public ImmutableArray<string> Scopes { get; }
}

public sealed record Account
{
    public Account(string id, string? displayName = null)
    {
        Id = Metadata.Required(id);
        DisplayName = displayName is null ? Id : Metadata.Required(displayName);
    }

    public string Id { get; }
    public string DisplayName { get; }
}

/// <summary>Only non-secret metadata can be serialized. Reveal the value solely at the trusted transport boundary.</summary>
public sealed class BearerToken
{
    private readonly string _value;

    public BearerToken(string value, DateTimeOffset expiresOn, string accountId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        if (value.Any(c => c is <= ' ' or >= '\u007f')) throw new ArgumentException("Invalid token format.", nameof(value));
        _value = value;
        ExpiresOn = expiresOn;
        AccountId = Metadata.Required(accountId);
    }

    public DateTimeOffset ExpiresOn { get; }
    public string AccountId { get; }
    public string Reveal() => _value;
    public override string ToString() => "[redacted bearer token]";
}

/// <summary>Providers are bound to one target. Partition must identify the issuer, application, client and account selection namespace.</summary>
public interface IAuthenticationProvider
{
    TokenTarget Target { get; }
    string Partition { get; }
    ValueTask<Account?> GetAccountAsync(CancellationToken cancellationToken);
    /// <summary>Must never prompt. Signal AuthError.InteractionRequired if the provider requires an operator.</summary>
    ValueTask<BearerToken> AcquireSilentAsync(Account account, CancellationToken cancellationToken);
}

public interface IInteractiveProvider : IAuthenticationProvider
{
    ValueTask<Account> SignInAsync(CancellationToken cancellationToken);
}

/// <summary>Implemented by both bare token sources and policy-bound access leases.</summary>
public interface IBearerSource
{
    TokenTarget Target { get; }
    ValueTask<BearerToken> GetTokenAsync(CancellationToken cancellationToken = default);
}

public enum AuthError
{
    AuthenticationFailed, InteractionRequired, InteractionUnavailable, PolicyBlocked, AccountChanged,
    InvalidToken, Denied, Expired, Revoked, CapabilityDenied, TargetMismatch, DiscoveryFailed, InteractionCancelled
}

/// <summary>Safe to report. Raw provider payloads and exception messages must stay out of this error.</summary>
public sealed class Mofta7Exception(AuthError error, int? providerCode = null, Guid? correlationId = null)
    : Exception($"Mofta7: {error}.")
{
    public AuthError Error { get; } = error;
    public int? ProviderCode { get; } = providerCode;
    public Guid? CorrelationId { get; } = correlationId;
}

public static class Metadata
{
    public static string Required(string value, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(value))] string? name = null)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 1024 || value.Any(char.IsControl))
            throw new ArgumentException("Expected nonempty metadata up to 1024 characters, without controls.", name);
        return value;
    }

    /// <summary>Hash a structured sequence of non-secret values without ambiguities due to delimiters.</summary>
    public static string Fingerprint(params object?[] fields) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(fields)));
}

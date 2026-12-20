using System.Text.Json;
using Azure.Core;
using Azure.Identity;
using Microsoft.Identity.Client;

namespace Mofta7.Entra;

/// <summary>Use one private partition per application and user profile. Persistence is off unless a directory is supplied.</summary>
public sealed record EntraOptions(Guid TenantId, Guid ClientId, string Application)
{
    public Uri RedirectUri { get; init; } = new("http://localhost/");
    public Uri AuthorityHost { get; init; } = AzureAuthorityHosts.AzurePublicCloud;
    public string? ProtectedCacheDirectory { get; init; }
}

/// <summary>Delegated, single-tenant public client. Only SignInAsync can launch the system browser.</summary>
public sealed class EntraProvider : IInteractiveProvider
{
    private readonly EntraOptions _options;
    private readonly string? _recordPath;
    private readonly string _cacheName;
    private readonly Func<InteractiveBrowserCredentialOptions, InteractiveBrowserCredential> _factory;
    private sealed record Session(AuthenticationRecord Record, InteractiveBrowserCredential Credential);
    private volatile Session? _session;

    public EntraProvider(TokenTarget target, EntraOptions options) : this(target, options, o => new(o)) { }

    internal EntraProvider(TokenTarget target, EntraOptions options,
        Func<InteractiveBrowserCredentialOptions, InteractiveBrowserCredential> factory)
    {
        var redirect = options.RedirectUri;
        var authority = options.AuthorityHost;
        if (!authority.IsAbsoluteUri || authority.Scheme != Uri.UriSchemeHttps || authority.UserInfo.Length != 0 ||
            authority.AbsolutePath != "/" || authority.Query.Length != 0 || authority.Fragment.Length != 0)
            throw new ArgumentException("Provide an HTTPS Entra authority host.", nameof(options));
        if (options.ClientId == Guid.Empty || options.TenantId == Guid.Empty || target.Scopes.IsEmpty ||
            !redirect.IsAbsoluteUri || redirect.Scheme != Uri.UriSchemeHttp || !redirect.IsLoopback ||
            redirect.UserInfo.Length != 0 || redirect.Query.Length != 0 || redirect.Fragment.Length != 0)
            throw new ArgumentException("Provide client and tenant IDs, delegated scopes and a registered loopback HTTP redirect.");

        Target = target;
        _options = options;
        _factory = factory;
        var directory = options.ProtectedCacheDirectory is null ? null : Path.GetFullPath(options.ProtectedCacheDirectory);
        Partition = Metadata.Fingerprint("entra", Metadata.Required(options.Application), authority.AbsoluteUri, options.TenantId,
            options.ClientId, redirect.AbsoluteUri, directory);
        _cacheName = "Mofta7-" + Metadata.Fingerprint(Partition, target.Endpoint.AbsoluteUri, target.Scopes);
        if (directory != null) _recordPath = Path.Combine(directory, _cacheName + ".account.json");
    }

    public TokenTarget Target { get; }
    public string Partition { get; }

    private InteractiveBrowserCredential Credential(AuthenticationRecord? record) => _factory(new()
    {
        ClientId = _options.ClientId.ToString(),
        TenantId = _options.TenantId.ToString(),
        RedirectUri = _options.RedirectUri,
        AuthorityHost = _options.AuthorityHost,
        DisableAutomaticAuthentication = true,
        AuthenticationRecord = record,
        TokenCachePersistenceOptions = _recordPath == null ? null : new()
        {
            Name = _cacheName,
            UnsafeAllowUnencryptedStorage = false
        }
    });

    private Account? Validate(AuthenticationRecord? record) => record != null &&
        Guid.TryParse(record.TenantId, out var tenant) && tenant == _options.TenantId &&
        Guid.TryParse(record.ClientId, out var client) && client == _options.ClientId &&
        !string.IsNullOrWhiteSpace(record.HomeAccountId)
        ? new(record.HomeAccountId, string.IsNullOrWhiteSpace(record.Username) ? null : record.Username) : null;

    private AuthenticationRecord? ReadRecord(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_recordPath == null) return _session?.Record;
        try
        {
            using var stream = new FileStream(_recordPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            // The SDK's HomeAccountId getter assumes the record contained a non-null account ID.
            // Treat an incomplete, oversized or malformed file like a missing selection.
            if (stream.Length is 0 or > 65536) return null;
            using var doc = JsonDocument.Parse(stream);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("homeAccountId", out var home) || home.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(home.GetString()) ||
                doc.RootElement.EnumerateObject().GroupBy(p => p.Name).Any(g => g.Count() > 1)) return null;
            stream.Position = 0;
            return AuthenticationRecord.Deserialize(stream, ct);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException or JsonException
            or FormatException or InvalidOperationException or InvalidDataException or ArgumentException)
        {
            return null;
        }
    }

    public ValueTask<Account?> GetAccountAsync(CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(Validate(ReadRecord(cancellationToken)));

    public async ValueTask<Account> SignInAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var credential = Credential(null);
        AuthenticationRecord record;
        try
        {
            record = await credential.AuthenticateAsync(new TokenRequestContext(Target.Scopes.ToArray()), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception e) when (e is AuthenticationFailedException or MsalException) { throw Classify(e); }
        var account = Validate(record) ?? throw new Mofta7Exception(AuthError.AccountChanged);
        cancellationToken.ThrowIfCancellationRequested();
        if (_recordPath != null) await SaveAsync(record, cancellationToken).ConfigureAwait(false);
        _session = new(record, credential);
        return account;
    }

    private async Task SaveAsync(AuthenticationRecord record, CancellationToken ct)
    {
        // AuthenticationRecord is account-selection metadata only. Azure.Identity owns all token persistence.
        var root = Path.GetDirectoryName(_recordPath!)!;
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(root);
        else Directory.CreateDirectory(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var tmp = _recordPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using (var stream = new FileStream(tmp, options))
                await record.SerializeAsync(stream, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            File.Move(tmp, _recordPath!, overwrite: true);
        }
        finally { File.Delete(tmp); }
    }

    public async ValueTask<BearerToken> AcquireSilentAsync(Account account, CancellationToken cancellationToken = default)
    {
        var record = ReadRecord(cancellationToken);
        var current = Validate(record) ?? throw new Mofta7Exception(AuthError.InteractionRequired);
        if (current.Id != account.Id) throw new Mofta7Exception(AuthError.AccountChanged);
        var session = _session;
        if (session?.Record.HomeAccountId != account.Id)
            _session = session = new(record!, Credential(record));
        try
        {
            var token = await session.Credential.GetTokenAsync(new TokenRequestContext(Target.Scopes.ToArray()), cancellationToken)
                .ConfigureAwait(false);
            if (Validate(ReadRecord(cancellationToken))?.Id != account.Id) throw new Mofta7Exception(AuthError.AccountChanged);
            return new(token.Token, token.ExpiresOn, account.Id);
        }
        catch (Exception e) when (e is AuthenticationFailedException or MsalException) { throw Classify(e); }
    }

    internal static Mofta7Exception Classify(Exception error)
    {
        bool interaction = false;
        Guid? correlation = null;
        for (Exception? e = error; e != null; e = e.InnerException)
        {
            interaction |= e is AuthenticationRequiredException or MsalUiRequiredException;
            if (e is not MsalServiceException service) continue;
            if (Guid.TryParse(service.CorrelationId, out var id)) correlation = id;
            if (service.ResponseBody is not { Length: > 0 } body) continue;
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("error_codes", out var codes)
                    && codes.ValueKind == JsonValueKind.Array)
                    foreach (var code in codes.EnumerateArray())
                        if (code.ValueKind == JsonValueKind.Number && code.TryGetInt32(out int n) &&
                            n is 53000 or 53001 or 53002 or 53003 or 53009 or 530084)
                            return new(AuthError.PolicyBlocked, n, correlation);
            }
            catch (JsonException) { }
        }
        return new(interaction ? AuthError.InteractionRequired : AuthError.AuthenticationFailed, correlationId: correlation);
    }
}

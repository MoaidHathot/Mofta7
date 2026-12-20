using System.Collections.Immutable;
using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Mofta7.Coordination;
using Mofta7.Http;

namespace Mofta7.Mcp;

public sealed record McpConnectionOptions
{
    public TimeSpan DiscoveryTimeout { get; init; } = TimeSpan.FromMinutes(1);
    public TimeSpan CallTimeout { get; init; } = TimeSpan.FromMinutes(2);
    /// <summary>Null delegates negotiation to the MCP SDK. Pin only for servers with known protocol requirements.</summary>
    public string? ProtocolVersion { get; init; }
}

/// <summary>Metadata without a handle to the upstream client. Descriptions and schemas are untrusted server content.</summary>
public sealed record AuthorizedTool(string Name, string? Description, JsonElement InputSchema);

/// <summary>
/// Streamable HTTP client for one admitted operation. Dispose before disposing the caller-owned lease.
/// The same case-sensitive allowlist applies to discovery and invocation.
/// </summary>
public sealed class AuthorizedMcpClient : IAsyncDisposable
{
    private readonly AccessLease _lease;
    private readonly McpClient _client;
    private readonly HttpClientTransport _transport;
    private readonly SessionTokens _tokens;
    private readonly TimeSpan _timeout;
    private int _disposed;

    // The MCP SDK can send an authenticated session DELETE during DisposeAsync. Never prompt on that path.
    private sealed class SessionTokens(AccessLease lease) : IBearerSource
    {
        public volatile bool Closing;
        public TokenTarget Target => lease.Target;
        public ValueTask<BearerToken> GetTokenAsync(CancellationToken ct = default) => Closing
            ? lease.GetTokenSilentlyAsync(ct) : lease.GetTokenAsync(ct);
    }

    private AuthorizedMcpClient(AccessLease lease, McpClient client, HttpClientTransport transport, SessionTokens tokens,
        ImmutableArray<AuthorizedTool> tools, TimeSpan timeout)
    {
        _lease = lease;
        _client = client;
        _transport = transport;
        _tokens = tokens;
        _timeout = timeout;
        Tools = tools;
    }

    public ImmutableArray<AuthorizedTool> Tools { get; }

    public static Task<AuthorizedMcpClient> ConnectAsync(AccessLease lease, McpConnectionOptions? options = null,
        CancellationToken cancellationToken = default) =>
        ConnectAsync(lease, s => new BearerHandler(s), options ?? new(), cancellationToken);

    internal static async Task<AuthorizedMcpClient> ConnectAsync(AccessLease lease, Func<IBearerSource, BearerHandler> handler,
        McpConnectionOptions options, CancellationToken cancellationToken = default)
    {
        foreach (var timeout in new[] { options.DiscoveryTimeout, options.CallTimeout })
            if (timeout != Timeout.InfiniteTimeSpan && (timeout <= TimeSpan.Zero || timeout.TotalMilliseconds > int.MaxValue))
                throw new ArgumentOutOfRangeException(nameof(options), "Invalid discovery or call timeout.");
        var activity = Guid.NewGuid();
        var tokens = new SessionTokens(lease);
        var http = new HttpClient(handler(tokens)) { Timeout = options.CallTimeout };
        var transport = new HttpClientTransport(new()
        {
            Endpoint = lease.Target.Endpoint,
            Name = lease.Target.Name,
            TransportMode = HttpTransportMode.StreamableHttp,
            EnableStandaloneGetStream = false,
            MaxReconnectionAttempts = 0
        }, http, ownsHttpClient: true);
        McpClient? client = null;
        try
        {
            await lease.ReportAsync(activity, AccessStage.Discovering).ConfigureAwait(false);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lease.Lifetime, cancellationToken);
            deadline.CancelAfter(options.DiscoveryTimeout);
            var ct = deadline.Token;
            client = await McpClient.CreateAsync(transport, new McpClientOptions
            {
                InitializationTimeout = options.DiscoveryTimeout,
                ProtocolVersion = options.ProtocolVersion
            }, cancellationToken: ct).ConfigureAwait(false);
            var discovered = await client.ListToolsAsync(cancellationToken: ct).ConfigureAwait(false);
            var approved = ImmutableArray.CreateBuilder<AuthorizedTool>(lease.Context.Capabilities.Length);
            foreach (var name in lease.Context.Capabilities)
            {
                var matching = discovered.Where(t => t.ProtocolTool.Name == name).Take(2).ToArray();
                if (matching.Length != 1) throw new Mofta7Exception(AuthError.DiscoveryFailed);
                var tool = matching[0].ProtocolTool;
                approved.Add(new(name, tool.Description, tool.InputSchema.Clone()));
            }
            await lease.RequireAsync(lease.Context.Capabilities[0], ct).ConfigureAwait(false);
            await lease.ReportAsync(activity, AccessStage.Discovered).ConfigureAwait(false);
            return new(lease, client, transport, tokens, approved.MoveToImmutable(), options.CallTimeout);
        }
        catch (Exception ex)
        {
            tokens.Closing = true;
            try { if (client != null) await client.DisposeAsync().ConfigureAwait(false); }
            finally { await transport.DisposeAsync().ConfigureAwait(false); }
            await lease.ReportAsync(activity, ex is OperationCanceledException ? AccessStage.Cancelled : AccessStage.Failed,
                error: (ex as Mofta7Exception)?.Error ?? AuthError.DiscoveryFailed).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Calls a verified tool once. Check IsError and StructuredContent on the returned MCP response.</summary>
    public async Task<CallToolResult> CallToolAsync(string name, IReadOnlyDictionary<string, object?>? arguments = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_lease.Lifetime, cancellationToken);
        deadline.CancelAfter(_timeout);
        await _lease.RequireAsync(name, deadline.Token).ConfigureAwait(false);
        var activity = Guid.NewGuid();
        await _lease.ReportAsync(activity, AccessStage.Invoking, name).ConfigureAwait(false);
        CallToolResult result;
        try
        {
            result = await _client.CallToolAsync(name, arguments, cancellationToken: deadline.Token).ConfigureAwait(false);
            await _lease.RequireAsync(name, deadline.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await _lease.ReportAsync(activity, ex is OperationCanceledException ? AccessStage.Cancelled : AccessStage.Failed,
                name, (ex as Mofta7Exception)?.Error).ConfigureAwait(false);
            throw;
        }
        await _lease.ReportAsync(activity, result.IsError == true ? AccessStage.Failed : AccessStage.Succeeded, name).ConfigureAwait(false);
        return result;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _tokens.Closing = true;
        try { await _client.DisposeAsync().ConfigureAwait(false); }
        finally { await _transport.DisposeAsync().ConfigureAwait(false); }
    }
}

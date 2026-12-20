using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using Mofta7.Coordination;
using Mofta7.Http;
using Mofta7.Mcp;
using Mofta7.Policies;
using static Mofta7.Tests.CoordinationTests;

namespace Mofta7.Tests;

public class TransportTests
{
    [Fact]
    public async Task InvalidEndpointsAndMethodsAreRejectedBeforeAcquisition()
    {
        var id = new TestIdentity();
        using var http = new HttpClient(new BearerHandler(new TokenSource(id), r => r.Method == HttpMethod.Get));
        foreach (var uri in new[] { "https://other.test/mcp", "https://example.test:8443/mcp", "http://example.test/mcp",
                     "https://example.test/MCP", "https://example.test/mcp/nested", "https://example.test/mcp?q=1" })
            await Assert.ThrowsAsync<Mofta7Exception>(() => http.GetAsync(uri));
        using var request = new HttpRequestMessage(HttpMethod.Get, id.Target.Endpoint);
        request.Headers.Host = "other.test";
        await Assert.ThrowsAsync<Mofta7Exception>(() => http.SendAsync(request));
        await Assert.ThrowsAsync<Mofta7Exception>(() => http.PostAsync(id.Target.Endpoint, null));
        Assert.Equal(0, id.Acquisitions);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.TemporaryRedirect)]
    public async Task DoesNotRetryOrRetainTheHeader(HttpStatusCode status)
    {
        var id = new TestIdentity();
        var calls = 0;
        using var http = new HttpClient(new BearerHandler(new TokenSource(id), new Handler((r, _) =>
        {
            Assert.Equal("Bearer synthetic-1", r.Headers.Authorization?.ToString());
            calls++;
            return Task.FromResult(new HttpResponseMessage(status) { Headers = { Location = new("https://other.test/") } });
        })));
        using var request = new HttpRequestMessage(HttpMethod.Post, id.Target.Endpoint);
        using var response = await http.SendAsync(request);
        Assert.Equal(status, response.StatusCode);
        Assert.Equal(1, calls);
        Assert.Null(request.Headers.Authorization);
    }

    [Fact]
    public async Task McpNegotiatesFiltersAndReauthenticatesOnceBeforeDispatchThenEnforcesRevocation()
    {
        var id = new TestIdentity();
        var gate = new ApprovalGate(new() { Remember = RememberPolicy.Session }, Remember);
        var audit = new MemoryAuditLog();
        var service = new AccessCoordinator(new(id), gate, new DelegateSignInHandler((_, _) => Task.FromResult(new SignInAnswer(true, "op"))), audit);
        using var lease = await service.AuthorizeAsync(Read());
        var server = new McpFixture("read", "write");
        await using var client = await server.ConnectAsync(lease);
        Assert.Equal("read", Assert.Single(client.Tools).Name);
        await Assert.ThrowsAsync<Mofta7Exception>(() => client.CallToolAsync("write"));
        await Assert.ThrowsAsync<Mofta7Exception>(() => client.CallToolAsync("READ"));
        Assert.Empty(server.Calls);
        id.Expired = true;
        var result = await client.CallToolAsync("read", new Dictionary<string, object?> { ["subject"] = "fixture" });
        Assert.Equal(1, id.Interactions);
        Assert.Equal("read", Assert.Single(server.Calls));
        Assert.Equal("fixture", Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
        Assert.True(result.StructuredContent!.Value.GetProperty("ok").GetBoolean());
        Assert.Equal(server.Requests, server.Tokens.Distinct().Count());
        var activity = (await audit.ReadAsync()).Select(e => e.Event).Where(e => e.Capability == "read").ToArray();
        Assert.Equal([AccessStage.Succeeded, AccessStage.Invoking], activity.Select(e => e.Stage));
        Assert.Single(activity.Select(e => e.ActivityId).Distinct());
        await gate.RevokeAsync(lease.Permit!.Grant!.Id);
        await Assert.ThrowsAsync<Mofta7Exception>(() => client.CallToolAsync("read"));
        Assert.Single(server.Calls);
    }

    [Fact]
    public async Task ExpiredCredentialsOnMcpSessionTeardownDoNotPrompt()
    {
        var provider = new TestIdentity();
        var service = new AccessCoordinator(new(provider), signIn: new DelegateSignInHandler((_, _) =>
            Task.FromResult(new SignInAnswer(true, "op"))));
        using var lease = await service.AuthorizeAsync(Read());
        var fixture = new McpFixture("read");
        var client = await fixture.ConnectAsync(lease);
        var before = provider.Acquisitions;
        provider.Expired = true;
        await client.DisposeAsync();
        Assert.True(provider.Acquisitions > before);
        Assert.Equal(0, provider.Interactions);
    }

    [Fact]
    public async Task NoPartialDiscoveryAndNoCallAfterLeaseEnds()
    {
        var service = new AccessCoordinator(new(new TestIdentity()));
        using var lease = await service.AuthorizeAsync(new("app", "run", "op", ["read", "other"]));
        var failure = await Assert.ThrowsAsync<Mofta7Exception>(() => new McpFixture("read").ConnectAsync(lease));
        Assert.Equal(AuthError.DiscoveryFailed, failure.Error);
        var fixture = new McpFixture("read", "other");
        await using var client = await fixture.ConnectAsync(lease);
        lease.Dispose();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.CallToolAsync("read"));
        Assert.Empty(fixture.Calls);
    }

    // Real HttpClientTransport, MCP serialization, handshake, paged discovery and tool invocation. Only the network is replaced.
    private sealed class McpFixture(params string[] names)
    {
        public readonly List<string> Calls = [];
        public readonly List<string> Tokens = [];
        public int Requests;

        public Task<AuthorizedMcpClient> ConnectAsync(AccessLease lease) => AuthorizedMcpClient.ConnectAsync(lease,
            source => new BearerHandler(source, new Handler(RespondAsync)), new McpConnectionOptions
            {
                DiscoveryTimeout = TimeSpan.FromSeconds(5),
                CallTimeout = TimeSpan.FromSeconds(5),
                ProtocolVersion = "2025-11-25"
            });

        private async Task<HttpResponseMessage> RespondAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests++;
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Tokens.Add(request.Headers.Authorization!.Parameter!);
            Assert.Equal("https://example.test/mcp", request.RequestUri!.AbsoluteUri);
            if (request.Method == HttpMethod.Delete) return new(HttpStatusCode.NoContent);
            var message = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            var method = message.GetProperty("method").GetString();
            if (!message.TryGetProperty("id", out var id)) return new(HttpStatusCode.Accepted);
            object result;
            switch (method)
            {
                case "initialize":
                    result = new { protocolVersion = "2025-11-25", capabilities = new { tools = new { } }, serverInfo = new { name = "test", version = "1" } };
                    break;
                case "tools/list":
                    var page = message.TryGetProperty("params", out var p) && p.TryGetProperty("cursor", out var cursor)
                        ? int.Parse(cursor.GetString()!) : 0;
                    result = new
                    {
                        tools = names.Skip(page).Take(1).Select(name => new { name, inputSchema = new { type = "object" } }),
                        nextCursor = page + 1 < names.Length ? (page + 1).ToString() : null
                    };
                    break;
                case "tools/call":
                    var args = message.GetProperty("params");
                    Calls.Add(args.GetProperty("name").GetString()!);
                    var text = args.GetProperty("arguments").GetProperty("subject").GetString();
                    result = new { content = new[] { new { type = "text", text } }, structuredContent = new { ok = true } };
                    break;
                default: throw new InvalidOperationException(method);
            }
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { jsonrpc = "2.0", id, result }) };
            if (method == "initialize") response.Headers.Add("Mcp-Session-Id", "fixture-session");
            return response;
        }
    }
}

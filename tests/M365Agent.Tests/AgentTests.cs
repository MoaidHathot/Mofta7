using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Copilot;
using Microsoft.Extensions.Logging;
using Mofta7;
using Mofta7.Coordination;
using Mofta7.Http;
using Mofta7.Mcp;
using Mofta7.Policies;
using Mofta7.Tests;

namespace M365Agent.Tests;

public class AgentTests
{
    [Fact]
    public void ProfilesResolveAllSixCapabilitiesAndBoundTheScopeOfAMinimalRequest()
    {
        var tenant = Guid.NewGuid();
        var current = Workloads.Select("all", tenant, false);
        var target = Workloads.Target(Assert.Single(current.GroupBy(w => w.Endpoint)));
        Assert.Equal("https://workiq.svc.cloud.microsoft/mcp", target.Endpoint.AbsoluteUri);
        Assert.Equal(6, current.Select(w => w.FunctionName).Distinct().Count());
        Assert.Equal(["ask", "fetch", "retrieve"], current.Select(w => w.Tool).Distinct().Order().ToArray());
        var profile = Assert.Single(Workloads.Select("me", tenant, false));
        Assert.Equal("api://workiq.svc.cloud.microsoft/WorkIQ.Read", profile.Scope);
        var legacy = Workloads.Select("all", tenant, true);
        Assert.Equal(6, legacy.Select(w => w.Endpoint).Distinct().Count());
        Assert.All(legacy.Where(w => w.Name != "workiq"), w => Assert.StartsWith(
            $"https://agent365.svc.cloud.microsoft/agents/tenants/{tenant}/servers/", w.Endpoint.AbsoluteUri));
        Assert.Throws<ArgumentException>(() => Workloads.Select("send-email", tenant, false));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AllWorkloadsUseTheAuthenticatedMcpClientAndRefuseDuplicateInvocations(bool legacy)
    {
        var selected = Workloads.Select("all", Guid.NewGuid(), legacy);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        foreach (var group in selected.GroupBy(w => w.Endpoint))
        {
            var fixture = new RemoteFixture(group);
            using var lease = await fixture.AuthorizeAsync(deadline.Token);
            await using var client = await fixture.ConnectAsync(lease);
            foreach (var w in group)
            {
                var fn = CopilotAgent.Function(w, client, "search text", deadline.Token);
                var response = await fn.InvokeAsync(cancellationToken: deadline.Token);
                Assert.Contains(fixture.Marker, response!.ToString());
                Assert.Contains("Already called", (await fn.InvokeAsync(cancellationToken: deadline.Token))!.ToString());
            }
            Assert.Equal(group.Select(w => w.Tool), fixture.Calls.Select(c => c.GetProperty("name").GetString()));
        }
    }

    [Fact, Trait("Category", "CopilotRuntime")]
    public async Task PinnedCopilotRuntimeCallsOnlyOurCustomToolAndReceivesStructuredMcpData()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var group = Workloads.Select("me", Guid.NewGuid(), false).GroupBy(w => w.Endpoint).Single();
        var fixture = new RemoteFixture(group);
        using var lease = await fixture.AuthorizeAsync(deadline.Token);
        await using var client = await fixture.ConnectAsync(lease);
        const string question = "Read my profile.";
        var function = CopilotAgent.Function(group.Single(), client, question, deadline.Token);
        var session = CopilotAgent.Session([function], "gpt-4o");
        // The real SDK and its pinned CLI run locally. Only this loopback fixture handles inference.
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        builder.Logging.ClearProviders();
        await using var model = builder.Build();
        var requests = new ConcurrentQueue<JsonElement>();
        model.MapPost("/v1/chat/completions", async (HttpContext ctx) =>
        {
            var payload = await ctx.Request.ReadFromJsonAsync<JsonElement>(ctx.RequestAborted);
            requests.Enqueue(payload);
            var hasData = payload.GetProperty("messages").GetRawText().Contains(fixture.Marker, StringComparison.Ordinal);
            var call = !hasData && requests.Count == 1;
            object delta = call
                ? new
                {
                    role = "assistant",
                    tool_calls = new[] { new { index = 0, id = "call_1", type = "function",
                    function = new { name = function.Name, arguments = "{}" } } }
                }
                : new { role = "assistant", content = hasData ? "Profile verified" : "Missing profile" };
            if (payload.TryGetProperty("stream", out var stream) && stream.ValueKind == JsonValueKind.True)
            {
                ctx.Response.ContentType = "text/event-stream";
                foreach (var choice in new object[] { new { index = 0, delta },
                             new { index = 0, delta = new { }, finish_reason = call ? "tool_calls" : "stop" } })
                {
                    var chunk = new
                    {
                        id = "chatcmpl-1",
                        @object = "chat.completion.chunk",
                        model = "gpt-4o",
                        created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                        choices = new[] { choice }
                    };
                    await ctx.Response.WriteAsync($"data: {JsonSerializer.Serialize(chunk)}\n\n");
                }
                await ctx.Response.WriteAsync("data: [DONE]\n\n");
                return;
            }
            await ctx.Response.WriteAsJsonAsync(new
            {
                id = "chatcmpl-1",
                @object = "chat.completion",
                model = "gpt-4o",
                created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                choices = new[] { new { index = 0, message = delta, finish_reason = call ? "tool_calls" : "stop" } },
                usage = new { prompt_tokens = 10, completion_tokens = 5, total_tokens = 15 }
            });
        });
        await model.StartAsync(deadline.Token);
#pragma warning disable MCPSDK001
        session.GitHub.Capi = new CapiSessionOptions { Enabled = false };
        session.Inference.DefaultProvider = "fixture";
        session.Inference.Providers = [new NamedProviderConfig
        {
            Name = "fixture", Type = "openai", BaseUrl = model.Urls.Single() + "/v1", ApiKey = "synthetic"
        }];
#pragma warning restore MCPSDK001
        var answer = await CopilotAgent.AskAsync(session, question, deadline.Token, useLoggedInUser: false);
        Assert.NotEmpty(requests);
        var tool = Assert.Single(requests.First().GetProperty("tools").EnumerateArray());
        Assert.Equal(function.Name, tool.GetProperty("function").GetProperty("name").GetString());
        Assert.Single(fixture.Calls);
        Assert.Contains("Profile verified", answer);
        Assert.All(requests, req => Assert.DoesNotContain("synthetic-", req.GetRawText()));
    }

    private sealed class RemoteFixture(IGrouping<Uri, Workload> workloads)
    {
        public string Marker { get; } = Guid.NewGuid().ToString("N");
        public ConcurrentQueue<JsonElement> Calls { get; } = new();

        public Task<AccessLease> AuthorizeAsync(CancellationToken ct)
        {
            var id = new TestIdentity { Target = Workloads.Target(workloads) };
            var approvals = new ApprovalGate(new() { Policy = ApprovalPolicy.Automatic });
            return new AccessCoordinator(new(id), approvals).AuthorizeAsync(new("test", "run", "fixture", workloads.Select(w => w.Tool)), ct);
        }

        public Task<AuthorizedMcpClient> ConnectAsync(AccessLease lease) => AuthorizedMcpClient.ConnectAsync(lease,
            source => new BearerHandler(source, new Handler(RespondAsync)), new McpConnectionOptions());

        private async Task<HttpResponseMessage> RespondAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal(workloads.Key, request.RequestUri);
            Assert.StartsWith("Bearer synthetic-", request.Headers.Authorization?.ToString());
            var message = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            if (!message.TryGetProperty("id", out var id)) return new(HttpStatusCode.Accepted);
            object result;
            switch (message.GetProperty("method").GetString())
            {
                case "server/discover":
                    return new(HttpStatusCode.OK)
                    {
                        Content = JsonContent.Create(new
                        { jsonrpc = "2.0", id, error = new { code = -32601, message = "Not supported" } })
                    };
                case "initialize":
                    result = new { protocolVersion = "2025-11-25", capabilities = new { tools = new { } }, serverInfo = new { name = "fixture", version = "1" } };
                    break;
                case "tools/list":
                    result = new
                    {
                        tools = workloads.Select(w => w.Tool).Append("delete_entity").Distinct()
                        .Select(name => new { name, inputSchema = new { type = "object" } })
                    };
                    break;
                case "tools/call":
                    Calls.Enqueue(message.GetProperty("params"));
                    result = new { content = Array.Empty<object>(), structuredContent = new { displayName = Marker } };
                    break;
                default: throw new InvalidOperationException();
            }
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { jsonrpc = "2.0", id, result }) };
        }
    }
}

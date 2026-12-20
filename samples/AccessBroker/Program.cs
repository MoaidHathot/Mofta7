using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Mofta7;
using Mofta7.AspNetCore;
using Mofta7.Coordination;
using Mofta7.Mcp;
using Mofta7.Policies;

// A fixed, loopback-only example for one OS user. Clients can ask for a profile, never a credential or an arbitrary URL.
var live = args.Contains("--workiq");
var builder = WebApplication.CreateBuilder();
builder.WebHost.ConfigureKestrel(k => k.ListenLocalhost(7457, listener => listener.UseHttps()));
var credentials = new BrokerCredentials(
    Environment.GetEnvironmentVariable("MOFTA7_OPERATOR_PASSWORD"),
    Environment.GetEnvironmentVariable("MOFTA7_AGENT_PASSWORD"));
builder.Services.AddSingleton(credentials);
builder.Services.AddAuthentication("sample").AddScheme<AuthenticationSchemeOptions, SampleAuthentication>("sample", _ => { });
builder.Services.AddAuthorizationBuilder()
    .AddPolicy("operator", p => p.RequireAuthenticatedUser().RequireRole("operator"))
    .AddPolicy("agent", p => p.RequireAuthenticatedUser().RequireRole("agent"));

var sdk = builder.Services.AddMofta7()
    .AddApprovals(new() { Remember = RememberPolicy.Session })
    .AddInbox(new() { AllowAutoApproval = !live })
    .ConfigureCoordination(new() { RequestTimeout = TimeSpan.FromMinutes(5), InteractionTimeout = TimeSpan.FromMinutes(3) })
    .AddAudit();
if (live)
{
    sdk.AddEntra(new("workiq", new("https://workiq.svc.cloud.microsoft/mcp"), ["api://workiq.svc.cloud.microsoft/WorkIQ.Read"]),
        new(Guid.Parse(Environment.GetEnvironmentVariable("MOFTA7_TENANT_ID")!),
            Guid.Parse(Environment.GetEnvironmentVariable("MOFTA7_CLIENT_ID")!), "Mofta7.AccessBroker"));
}
else sdk.AddProvider(_ => new DemoIdentity());

await using var app = builder.Build();
app.Use(async (context, next) =>
{
    var request = context.Request;
    context.Response.Headers.CacheControl = "no-store";
    if (!request.IsHttps || !string.Equals(request.Host.Value, "localhost:7457", StringComparison.OrdinalIgnoreCase))
    {
        context.Response.StatusCode = 400;
        return;
    }
    await next();
});
app.UseAuthentication();
app.UseAuthorization();
app.MapMofta7Inbox("operator", dashboard: true);
app.MapPost("/agent/profile", async (HttpContext http, AccessCoordinator access, CancellationToken ct) =>
{
    if (http.Request.Headers.ContainsKey("Origin") || http.Request.Headers["X-Mofta7-Client"] != "1") return Results.Forbid();
    try
    {
        var request = new AccessRequest("AccessBroker", Guid.NewGuid().ToString("N"), "Read profile", ["fetch"],
            live ? "Read my display name via Work IQ" : "Read a synthetic profile", revision: "1", initiator: "agent");
        using var lease = await access.AuthorizeAsync(request, ct);
        await lease.RequireAsync("fetch", ct);
        if (!live) return Results.Ok(new { displayName = "Sam Example" });
        await using var client = await AuthorizedMcpClient.ConnectAsync(lease, cancellationToken: ct);
        var result = await client.CallToolAsync("fetch", new Dictionary<string, object?>
        {
            ["entityUrls"] = new[] { "/me?$select=displayName" }
        }, ct);
        if (result.IsError == true || result.StructuredContent is not { } body ||
            !body.TryGetProperty("results", out var rows) || rows.GetArrayLength() != 1 ||
            !rows[0].TryGetProperty("data", out var data) || !data.TryGetProperty("displayName", out var name))
            return Results.StatusCode(502);
        return Results.Ok(new { displayName = name.GetString() });
    }
    catch (Mofta7Exception e) { return Results.StatusCode(e.Error == AuthError.Expired ? 408 : 403); }
    catch (OperationCanceledException) { return Results.StatusCode(408); }
    catch (Exception) { return Results.StatusCode(502); }
}).RequireAuthorization("agent");
await app.RunAsync();

sealed class DemoIdentity : IInteractiveProvider
{
    private Account? _account;
    public TokenTarget Target { get; } = new("fixture", new("https://example.invalid/mcp"), ["profile.read"]);
    public string Partition => "synthetic-only";
    public ValueTask<Account?> GetAccountAsync(CancellationToken ct) => ValueTask.FromResult(_account);
    public ValueTask<Account> SignInAsync(CancellationToken ct) => ValueTask.FromResult(_account = new Account("fixture", "Sam Example"));
    public ValueTask<BearerToken> AcquireSilentAsync(Account account, CancellationToken ct) =>
        ValueTask.FromResult(new BearerToken("synthetic", DateTimeOffset.UtcNow.AddMinutes(5), account.Id));
}

sealed class BrokerCredentials
{
    private readonly byte[] _operator;
    private readonly byte[] _agent;
    public BrokerCredentials(string? reviewer, string? agent)
    {
        if (reviewer is not { Length: >= 32 } || agent is not { Length: >= 32 } || reviewer == agent)
            throw new InvalidOperationException("Set unique random MOFTA7_OPERATOR_PASSWORD and MOFTA7_AGENT_PASSWORD (32+ characters).");
        _operator = SHA256.HashData(Encoding.UTF8.GetBytes("operator:" + reviewer));
        _agent = SHA256.HashData(Encoding.UTF8.GetBytes("agent:" + agent));
    }

    public string? Role(byte[] input)
    {
        var actual = SHA256.HashData(input);
        return CryptographicOperations.FixedTimeEquals(actual, _operator) ? "operator" :
            CryptographicOperations.FixedTimeEquals(actual, _agent) ? "agent" : null;
    }
}

sealed class SampleAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger,
    UrlEncoder encoder, BrokerCredentials credentials) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var value = Request.Headers.Authorization.ToString();
        if (!value.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase)) return Task.FromResult(AuthenticateResult.NoResult());
        try
        {
            var role = credentials.Role(Convert.FromBase64String(value[6..]));
            if (role != null)
            {
                var claims = new ClaimsIdentity([new(ClaimTypes.NameIdentifier, role), new(ClaimTypes.Role, role)], Scheme.Name);
                return Task.FromResult(AuthenticateResult.Success(new(new(claims), Scheme.Name)));
            }
        }
        catch (FormatException) { }
        return Task.FromResult(AuthenticateResult.Fail("Invalid sample credential."));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.Headers.WWWAuthenticate = "Basic realm=\"Mofta7\", charset=\"UTF-8\"";
        return base.HandleChallengeAsync(properties);
    }
}

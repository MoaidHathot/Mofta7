using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Mofta7.Inbox;

namespace Mofta7.AspNetCore;

public static class InboxEndpoints
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };
    private static readonly Lazy<string> Dashboard = new(() =>
    {
        using var stream = typeof(InboxEndpoints).Assembly.GetManifestResourceStream("Mofta7.AspNetCore.Dashboard.html")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    });

    /// <summary>Maps operator endpoints behind an existing named ASP.NET Core authorization policy.</summary>
    public static RouteGroupBuilder MapMofta7Inbox(this IEndpointRouteBuilder routes, string operatorPolicy,
        string prefix = "/mofta7", bool dashboard = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operatorPolicy);
        var group = routes.MapGroup(prefix).RequireAuthorization(operatorPolicy);
        group.AddEndpointFilter(async (invocation, next) =>
        {
            var http = invocation.HttpContext;
            var request = http.Request;
            var headers = http.Response.Headers;
            headers.CacheControl = "no-store";
            headers.XFrameOptions = "DENY";
            headers.XContentTypeOptions = "nosniff";
            headers["Referrer-Policy"] = "no-referrer";
            if (http.User.Identity?.IsAuthenticated != true || string.IsNullOrWhiteSpace(Reviewer(http)))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            var origin = request.Headers.Origin;
            if (origin.Count != 0 && (origin.Count != 1 || !string.Equals(origin.ToString(),
                $"{request.Scheme}://{request.Host}", StringComparison.OrdinalIgnoreCase)))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (!HttpMethods.IsGet(request.Method) && request.Headers["X-Mofta7-Operator"] != "1")
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            return await next(invocation);
        });
        if (dashboard) group.MapGet("/", (HttpContext http) =>
        {
            var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));
            http.Response.Headers.ContentSecurityPolicy = $"default-src 'none'; connect-src 'self'; style-src 'nonce-{nonce}'; " +
                $"script-src 'nonce-{nonce}'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
            return Results.Content(Dashboard.Value.Replace("__NONCE__", nonce, StringComparison.Ordinal), "text/html; charset=utf-8");
        });
        group.MapGet("/api", async (InboxOperations ops, long? before, CancellationToken ct) => Results.Json(new
        {
            ops.Inbox.Pending,
            ops.Inbox.AutoApprove,
            ops.Inbox.AllowsAutoApproval,
            Grants = await ops.GrantsAsync(ct),
            History = await ops.HistoryAsync(before ?? long.MaxValue, ct: ct)
        }, Json));
        group.MapPost("/api/requests/{id:guid}/{decision}", (Guid id, string decision, HttpContext http, InboxOperations ops) =>
        {
            InboxDecision? choice = decision switch
            {
                "sign-in" => InboxDecision.SignIn,
                "allow-once" => InboxDecision.AllowOnce,
                "remember" => InboxDecision.Remember,
                "deny" => InboxDecision.Deny,
                _ => null
            };
            if (choice == null) return Results.BadRequest();
            return ops.Inbox.Decide(id, choice.Value, Reviewer(http)!) ? Results.NoContent() : Results.Conflict();
        });
        group.MapPut("/api/auto-approve/{enabled:bool}", async (bool enabled, HttpContext http, InboxOperations ops) =>
        {
            if (!ops.Inbox.AllowsAutoApproval) return Results.StatusCode(StatusCodes.Status403Forbidden);
            await ops.Inbox.SetAutoApproveAsync(enabled, Reviewer(http)!);
            return Results.NoContent();
        });
        group.MapDelete("/api/grants/{id:guid}", async (Guid id, HttpContext http, InboxOperations ops, CancellationToken ct) =>
            await ops.RevokeAsync(id, Reviewer(http)!, ct) ? Results.NoContent() : Results.NotFound());
        return group;
    }

    private static string? Reviewer(HttpContext http) => http.User.FindFirstValue(ClaimTypes.NameIdentifier)
        ?? http.User.FindFirstValue("sub") ?? http.User.Identity?.Name;
}

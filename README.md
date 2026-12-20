# Mofta7 · مفتاح

**Composable authentication for .NET agents and the tools they use.**

[![CI](https://github.com/MoaidHathot/Mofta7/actions/workflows/ci.yml/badge.svg)](https://github.com/MoaidHathot/Mofta7/actions/workflows/ci.yml)
[![NuGet](https://img.shields.io/nuget/v/Mofta7.svg)](https://www.nuget.org/packages/Mofta7)

Mofta7 (Arabic for *key*) helps a host acquire tokens, pause work for an operator and give an agent access to a specific set of tools. Start with a token source. Add caching, approvals, an inbox or an authenticated transport as needed. There is no required workflow engine, database, UI or AI framework.

**Authentication and approval are independent.** A saved approval does not extend a token's life. An automatic decision can authorize application access; only an explicit sign-in can open a browser. Consent, MFA, Conditional Access and server permissions still apply.

**New in 0.3:** seven packages. `Mofta7.Core` includes the HTTP handler. `Mofta7` includes approvals, coordination, the inbox and DI. Install only the integrations you need. [Upgrading from 0.2](https://github.com/MoaidHathot/Mofta7/blob/main/docs/upgrading.md) covers package replacements, DI helpers and binary plug-ins.

## Pick a starting point

- [GitHub Copilot SDK + Microsoft 365](https://github.com/MoaidHathot/Mofta7/tree/main/samples/M365Agent): choose Calendar, Copilot, Me, Mail, Teams or hosted Work IQ. Run `--check` to verify discovery before using a model.
- [Local access broker](https://github.com/MoaidHathot/Mofta7/tree/main/samples/AccessBroker): run a browser inbox and a separate HTTP client with synthetic data, then opt in to a Work IQ profile lookup.
- [Integration guide](https://github.com/MoaidHathot/Mofta7/blob/main/docs/integration.md): provider contracts, policies, lifetimes, UI, audit and trust boundaries.
- [Existing hosts](https://github.com/MoaidHathot/Mofta7/blob/main/docs/host-integration.md): preserve a protected cache, migrate approvals and audit history, track grouped sign-in participants and validate a connection before admission.

## Authentication alone

Requires .NET 10. For a desktop or CLI using a registered Entra public client:

```sh
dotnet add package Mofta7.Entra
```

```csharp
using Mofta7;
using Mofta7.Entra;
using Mofta7.Http;

var target = new TokenTarget("profile", new("https://graph.microsoft.com/v1.0/me"),
    ["https://graph.microsoft.com/User.Read"]);
var identity = new EntraOptions(
    Guid.Parse(Environment.GetEnvironmentVariable("MOFTA7_TENANT_ID")!),
    Guid.Parse(Environment.GetEnvironmentVariable("MOFTA7_CLIENT_ID")!),
    "my-profile-app");
var tokens = new TokenSource(new EntraProvider(target, identity));

// In a desktop app, put this call in the Sign in button handler.
Console.Write("Sign in with Microsoft? [y/N] ");
if (!string.Equals(Console.ReadLine(), "y", StringComparison.OrdinalIgnoreCase)) return;
await tokens.SignInAsync();

using var http = new HttpClient(new BearerHandler(tokens, r => r.Method == HttpMethod.Get));
using var response = await http.GetAsync(target.Endpoint);
response.EnsureSuccessStatusCode();
```

Register `http://localhost/` as a mobile/desktop redirect or configure `EntraOptions.RedirectUri` to match your registered loopback URI. To persist credentials, set `ProtectedCacheDirectory` to a private application directory. Azure.Identity requires an OS-protected store. For background calls, `GetTokenAsync()` is silent and surfaces `Mofta7Exception` with `AuthError.InteractionRequired` when user action is necessary.

## Add a policy and a remote MCP

```sh
dotnet add package Mofta7
dotnet add package Mofta7.Entra
dotnet add package Mofta7.Mcp
dotnet add package Mofta7.AspNetCore
```

In an ASP.NET Core host with authentication and an existing **operator-only** authorization policy, configure named connections:

```csharp
using Mofta7;
using Mofta7.AspNetCore;
using Mofta7.Coordination;
using Mofta7.Entra;
using Mofta7.Mcp;
using Mofta7.Policies;

var resource = new TokenTarget("workiq", new("https://workiq.svc.cloud.microsoft/mcp"),
    ["api://workiq.svc.cloud.microsoft/WorkIQ.Read"]);
var identity = new EntraOptions(tenantId, clientId, "reports");

builder.Services.AddMofta7()
    .AddEntra(resource, identity)
    .AddApprovals(new() { Remember = RememberPolicy.For(TimeSpan.FromHours(8)) })
    .AddInbox()
    .AddAudit()
    .ConfigureCoordination(new() { RequestTimeout = TimeSpan.FromMinutes(5) });

// After building the app and configuring authentication/authorization middleware:
app.MapMofta7Inbox("Operators", dashboard: true); // /mofta7/
```

In a trusted operation handler, inject `Mofta7Client` and request just the tools you need:

```csharp
var request = new AccessRequest("reports", runId, "profile", ["fetch"],
    purpose: "Look up the signed-in user's display name", revision: "profile-v1");
using var lease = await client.Access("workiq").AuthorizeAsync(request, ct);
await using var mcp = await AuthorizedMcpClient.ConnectAsync(lease, cancellationToken: ct);
var result = await mcp.CallToolAsync("fetch", new Dictionary<string, object?>
{
    ["entityUrls"] = new[] { "/me?$select=displayName" }
}, ct);
// Check result.IsError, per-entity status and result.StructuredContent before consuming data.
```

An approval covers the exact named capabilities for **one operation**, which may include multiple calls. For per-invocation review create a new lease for each call. The host owns the target and validates tool arguments; approving a generic `fetch` tool alone cannot restrict which paths it reads. Expose narrow host functions to the model. The sample demonstrates this separation.

## Packages

| Package | Adds |
| --- | --- |
| [Mofta7.Core](https://www.nuget.org/packages/Mofta7.Core) | No NuGet dependencies. Provider contracts, token source, account binding, memory cache and endpoint-bound HTTP bearer transport. |
| [Mofta7](https://www.nuget.org/packages/Mofta7) | Core plus approval policies, grants, sign-in coordination, leases, operator inbox, notifications, audit, telemetry and fluent DI. |
| [Mofta7.Entra](https://www.nuget.org/packages/Mofta7.Entra) | Azure.Identity browser sign-in, protected persistence and an Azure `TokenCredential` adapter. |
| [Mofta7.OAuth](https://www.nuget.org/packages/Mofta7.OAuth) | OAuth 2.0 client credentials using Duende IdentityModel. |
| [Mofta7.Sqlite](https://www.nuget.org/packages/Mofta7.Sqlite) | Durable grants, mode settings and audit history for one local operator domain. |
| [Mofta7.Mcp](https://www.nuget.org/packages/Mofta7.Mcp) | Authenticated Streamable HTTP, verified discovery and exact tool enforcement. |
| [Mofta7.AspNetCore](https://www.nuget.org/packages/Mofta7.AspNetCore) | Protected operator API and optional embedded browser dashboard. |

Entra and OAuth providers each depend on Core and their own provider SDK. SQLite, MCP and ASP.NET Core depend on the primary SDK. For example, an Entra MCP agent can install `Mofta7.Entra` and `Mofta7.Mcp` together without pulling in SQLite, the OAuth adapter or a web framework.

## Build and verify

With .NET 10 and PowerShell 7.2+, run `./scripts/verify.ps1` from the repository. It performs locked restore, Release build, tests, packing, binary checks and a downstream install with a fresh package cache. The Copilot SDK downloads its pinned runtime on build. Tests use synthetic accounts, a local model fixture and MCP test handlers; no GitHub or Microsoft 365 login is required. See [verification and releases](https://github.com/MoaidHathot/Mofta7/blob/main/docs/releasing.md) for browser tests, offline runtime options and publication.

MIT licensed. The SDK is designed for trusted hosts. Read [security and integration boundaries](https://github.com/MoaidHathot/Mofta7/blob/main/docs/integration.md#trust-boundaries) before exposing an agent to protected resources.

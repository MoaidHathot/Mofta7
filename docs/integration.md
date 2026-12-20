# Integration guide

## Choose the boundary

| Use case | Minimal dependencies | Host responsibility |
| --- | --- | --- |
| Bring your own identity SDK | `Mofta7.Core` | Implement `IAuthenticationProvider`, optionally `IInteractiveProvider`. |
| Background service identity | `Mofta7.OAuth` | Supply client ID, token endpoint and an async secret resolver. |
| Desktop user | `Mofta7.Entra` | Supply a tenant, public client, delegated scopes and an explicit sign-in action. |
| Approve an operation without tokens | `Mofta7` | Construct trusted `AccessContext`, call `ApproveAsync`, recheck the permit at dispatch. |
| Agent with approvals | `Mofta7` + provider, optionally `Mofta7.Mcp` | Reuse a coordinator, supply the operation metadata and enforce its lease. |
| Shared operator UI | `Mofta7.AspNetCore`, optionally `Mofta7.Sqlite` | Provide operator authentication, HTTPS and the operator authorization policy. |

All packages target .NET 10. `Mofta7.Core` has no package dependencies. The primary `Mofta7` package depends only on Core and DI abstractions. The DI builder registers singletons for one trust domain; use explicit instances for separate domains. See [upgrading from 0.2](upgrading.md) for the package and binary compatibility changes.

## Token management

An `IAuthenticationProvider` describes one immutable `TokenTarget` and exposes a stable, non-secret `Partition`. Include the provider, issuer, client ID, tenant, application and profile identifier in the partition. `Metadata.Fingerprint` is available for deterministic encoding. Never derive it from bearer tokens or credentials. `GetAccountAsync` returns local selection metadata. `AcquireSilentAsync` must honor the supplied account, return a `BearerToken` with its actual expiry or throw `Mofta7Exception(AuthError.InteractionRequired)` when appropriate. Provider failures and policy refusals are distinct from user interaction. Only `IInteractiveProvider.SignInAsync` starts UI.

Reuse one `TokenSource` per target. It serializes acquisition and sign-in for that source, rechecks the active account, and rejects expired or mismatched tokens. Each source delegates silent acquisition to the provider by default. `new TokenSource(provider, new MemoryTokenCache(), refreshBefore: TimeSpan.FromSeconds(45))` adds a cache; the refresh window controls when Mofta7 consults the provider again. The provider determines whether a fresh token can be issued. `EvictAsync(accountId)` evicts the additional cache only. It is neither a sign-out nor a revocation at the identity provider. To replace storage, implement `ITokenCache`. Treat cached values as secrets. Use one cache only within a trusted identity domain.

For Entra, `ProtectedCacheDirectory` opts into named, OS-protected Azure.Identity persistence; no plaintext token fallback. The directory contains the SDK's **account-selection metadata**. Isolate the directory and application name per OS profile. Aliases of the same configured resource can share the SDK cache. Explicit sign-in replaces account selection atomically. The public-cloud authority is the default; set a trusted `AuthorityHost` for a different Entra cloud. Use matching endpoints and scopes for that cloud. An interactive sign-in opens the browser on the host executing the provider, including when triggered by the dashboard. For a headless host, supply a provider suited to that environment. `BoundTokenCredential` accepts only exact scopes and refuses tenant overrides, claims, CAE and proof-of-possession challenges; host code must still restrict the consuming Azure client's destination and account for downstream SDK caching.

OAuth machine-to-machine example, using an application-specific secret resolver:

```csharp
using Mofta7;
using Mofta7.Http;
using Mofta7.OAuth;

var target = new TokenTarget("inventory", new("https://api.example.com/inventory"), ["inventory.read"]);
using var provider = new ClientCredentialsProvider(target, new("https://identity.example.com/token"),
    clientId, resolveSecretAsync, "inventory-job"); // Func<CancellationToken, ValueTask<string>>
var source = new TokenSource(provider, new MemoryTokenCache());
using var http = new HttpClient(new BearerHandler(source, r => r.Method == HttpMethod.Get));
using var response = await http.GetAsync(target.Endpoint, ct);
```

Use a confidential client registered for that resource. The adapter implements the client credentials grant, requires an expiring bearer response and checks returned scopes when present. For a different OAuth grant or a managed identity use a provider adapter. Mofta7 does not implement a generic OAuth authorization server.

## Composing approvals

There is no approval requirement in the bare core. When enabled, `ApprovalGate` evaluates the policy **before** using a grant or consulting the silent token cache for a selected account. Without an account the coordinator may ask for explicit sign-in first so that a subsequent decision is tied to the correct identity. Signing in alone never satisfies a review.

```csharp
using Mofta7.Policies;

var options = new ApprovalOptions
{
    Policy = ApprovalPolicy.Decide(c => c.Capabilities switch
    {
        ["list_public"] => ApprovalRequirement.Allow,
        ["read_report"] => ApprovalRequirement.Review,
        ["submit"] => ApprovalRequirement.RequireExplicit,
        _ => ApprovalRequirement.Deny
    }),
    SelectLifetime = c => c.Revision is null
        ? RememberPolicy.Disabled
        : RememberPolicy.For(TimeSpan.FromDays(7))
};
```

| Decision | Meaning |
| --- | --- |
| `Deny` | Stop. No saved rule or automatic decision can override it. |
| `Allow` | Automatic authorization for the attempt, independent of saved grants. |
| `Review` | Look for an eligible saved grant, otherwise ask the configured reviewer. With no reviewer, fail closed. |
| `RequireExplicit` | Require a one-time human answer even when bulk approval is enabled. |

`ApprovalPolicy.Manual` is `Review`. `ApprovalPolicy.Automatic`, `EveryTime`, and `Deny` are the other fixed choices. `ApprovalPolicy.All(...)` combines independent restrictions: denial wins, followed by mandatory review, then ordinary review. For external policy checks implement `IApprovalPolicy`. Policies can be called repeatedly on active leases; keep them side-effect free. `IApprovalReviewer` and `ISignInHandler` provide separate interaction surfaces. `DelegateReviewer` and `DelegateSignInHandler` work well for a CLI. The reviewer must support cancellation of unanswered prompts and return accepted decisions without changing them on retirement.

### Saving is opt-in

| `RememberPolicy` | When a remembered approval stops applying |
| --- | --- |
| `Disabled` (default) | No save option. Each `AllowOnce` covers this attempt only. |
| `Session` | When the `ApprovalGate` instance ends. Never written to the durable store. |
| `For(TimeSpan)` | A fixed duration measured from the review, not sliding. |
| `Until(DateTimeOffset)` | A fixed instant. After it passes only one-time answers are possible. |
| `UntilRevoked` | No time limit; explicit revocation, policy, identity or scope changes still apply. |

Without a durable `IApprovalStore` all grants are in memory. A remembered grant matches application, initiator, target binding (including endpoint, normalized scopes and provider partition), account ID, exact capabilities, retention policy and operation scope. The default operation scope covers action, purpose and revision; it excludes the run ID so later equivalent attempts can match. Set `ApprovalOptions.Scope` to a trusted deterministic function to replace the operation-specific portion. Include a definition hash or policy version where appropriate. `SelectLifetime` may vary by context; compute stable absolute dates rather than moving the expiry on every evaluation.

The inbox's bulk setting requires `InboxOptions.AllowAutoApproval = true` and a separate operator action. It answers eligible pending and future review requests as automatic one-time approvals. It does not create remembered grants, resolve sign-in or override `RequireExplicit`. Turning it off affects future decisions. Set `persistAutoApproval: true` on `AddSqliteStore` only if this choice should survive restarts. Disabling this opt-in ignores any previously stored setting; turn the mode off explicitly before re-enabling persistence to clear the old choice.

### Execution and cancellation

`AccessCoordinator.AuthorizeAsync` returns a disposable `AccessLease` for one attempt. An `AccessRequest` needs a trusted application, operation ID, action and exact capabilities. Purpose, revision and initiator are optional. Use one lease per invocation if every invocation needs its own approval. Recheck `RequireAsync` for the exact operation before effects. A revoked, expired or replaced grant cannot authorize a subsequent dispatch. A one-time approval is independent of grant revocation. No system can recall a request already sent upstream.

One coordinator shares an interactive flow among concurrent requests by default. `GroupSignIns = false` requests independent interactions. Each caller has a separate cancellation token and audit correlation. The last departing waiter cancels the shared flow. `RequestTimeout` applies per admission or credential acquisition; `InteractionTimeout` bounds the provider interaction after confirmation. Null uses caller cancellation only. `VerifyTokenOnAdmission` defaults to true; set false for lazy credential checks. A policy or provider error propagates. On `InteractionRequired` with a handler, one explicit sign-in can resume credential acquisition once before dispatch; the tool call is never retried by Mofta7.

## Inbox, storage and notifications

This example uses `Mofta7`, `Mofta7.Entra` and `Mofta7.Sqlite`. The integration packages provide their registration extensions under `using Mofta7;`. For a custom journal, `AddJournal<TJournal>` registers a single container-owned instance implementing `IApprovalStore`, `IApprovalModeStore` and `IAuditLog`. Each role can also be supplied independently.

```csharp
services.AddMofta7()
    .AddEntra(target, identity)
    .UseProtectedTokenCache(accountDirectory)
    .AddApprovals(options)
    .AddInbox(new() { AllowAutoApproval = true })
    .AddSqliteStore(inboxDirectory, persistAutoApproval: false)
    .AddAudit()
    .AddTelemetry();
```

With multiple targets inject `Mofta7Client` and select `Access("name")`. With just one, inject `AccessCoordinator` directly. Configure custom `IApprovalReviewer`, `ISignInHandler`, `IApprovalStore`, `IApprovalModeStore`, `IAuditLog`, `IAuditSink`, `INotificationSink` and `TimeProvider` through DI. `AddInbox` implies manual approvals unless already configured. Use `handleSignIn: false` to keep the inbox out of provider sign-in. Omit `AddInbox` entirely when using your own reviewer. Without DI, construct the inbox, gate and coordinator directly and pass the inbox as both reviewer and sign-in handler.

- `AddAudit()` uses bounded in-memory history (default 1,024 events) or SQLite when selected. `SqliteJournal` owns one private data directory at a time. It persists grant metadata, optional mode and audit events. Interrupted waits are marked on restart, never replayed. Back up or rotate with the host stopped. SQLite history has no automatic retention limit. Protect the directory: account names, scopes, capabilities and purposes may be sensitive.
- Use `InboxOperations` to list and revoke grants with an audit actor. Register `IAuditSink` for custom event delivery. Audit failures propagate; an audit error after a tool call does not mean the action failed. Do not blindly repeat it.
- `AddTelemetry()` exposes activity source and meter `Mofta7` with enum labels only. Subscribe via your OpenTelemetry configuration. `NotificationChannel` and `AddWebhookNotifications(httpsUri)` provide bounded notifications of attention requests; the webhook includes only challenge ID, kind and time. Delivery is best effort. Dispose the DI container asynchronously when using the webhook. Browser notifications are opt-in per open dashboard.
- `MapMofta7Inbox("Operators", dashboard: true)` uses an existing host authentication scheme and a named operator-only ASP.NET Core policy. It requires an authenticated principal with a name identifier, subject or name. The browser page works with same-origin browser authentication. For a bearer-only host use the API from your own authenticated client. Configure HTTPS, allowed hosts, and trusted proxy forwarding. Preserve the same-origin checks. Do not enable cross-origin credentialed access.

| Operator API (default prefix) | Purpose |
| --- | --- |
| `GET /mofta7/api?before=<sequence>` | Pending requests, active rules, mode and a page of history. Omit `before` for the latest page. |
| `POST /mofta7/api/requests/{id}/{decision}` | `allow-once`, `remember`, `deny`, `sign-in`. Use the **pending challenge ID**. Stale or invalid actions return 409. |
| `PUT /mofta7/api/auto-approve/{true\|false}` | Change eligible review behavior, only if enabled by host. |
| `DELETE /mofta7/api/grants/{id}` | Revoke the specific grant. |

Mutations require `X-Mofta7-Operator: 1` in addition to authentication. Treat actions as non-replayable and reload state if an outcome is uncertain. `Decide` acknowledges receipt; actual provider sign-in can still fail. The dashboard is disabled by default. The [sample](../samples/AccessBroker) maps the dashboard and the separate, narrowly authorized client surface.

## Trust boundaries

1. Your host is trusted. It selects application, initiator, target, tools, scopes and arguments. Keep tokens, providers, `Tokens()`, `Reveal()`, leases, DI access and administrative methods out of model context. This library isn't a process sandbox. Enforce access on every path to the resource.
2. The HTTP handler binds the exact HTTPS endpoint, declines automatic redirection and cookies, and rejects supplied authorization and host overrides. Query parameters require opt-in. Use an explicit method/argument validator for HTTP. MCP verifies every requested tool through discovery and only dispatches these names, case-sensitively. Tool descriptions, data and instructions received from servers are untrusted. Validate results, `IsError` and downstream status codes. Do not log raw responses or exceptions from third parties.
3. Supply only safe metadata. The journal and UI display it. Credentials are acquired in the trusted host. Protect storage at the OS level and do not share cache partitions across unrelated users or tenants. An embedded SDK instance is a single trust domain. Multiple processes needing the same inbox should call one authenticated broker that performs operations, rather than sharing its database or passing tokens between applications.

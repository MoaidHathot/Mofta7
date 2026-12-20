# Integrating an existing host

An application with its own transport, reviewer authentication and UI can adopt individual packages. For example, [Orchestra](https://github.com/MoaidHathot/Orchestra) uses `Mofta7`, `Mofta7.Entra` and `Mofta7.Sqlite` with its existing MCP proxy. Core is transitive. No dependency on the host or its MCP version flows back into the SDK. See [upgrading](upgrading.md) for the 0.2 → 0.3 package changes.

## Wiring one operator domain

```csharp
using Mofta7;
using Mofta7.Coordination;
using Mofta7.Inbox;
using Mofta7.Policies;
using Mofta7.Sqlite;

// Create once for the domain; reuse its gate and inbox across connections.
using var journal = new SqliteJournal(privateDirectory);
using var inbox = new AuthenticationInbox(new() { AllowAutoApproval = true }, journal, journal);
var gate = new ApprovalGate(new()
{
    SelectLifetime = c => c.Revision is null ? RememberPolicy.Disabled : RememberPolicy.For(TimeSpan.FromDays(7)),
    Scope = c => Metadata.Fingerprint(c.Action, c.Purpose, c.Revision, c.Attributes["project"])
}, inbox, journal);
var coordinator = new AccessCoordinator(new TokenSource(provider), gate, inbox, journal,
    new() { TrackSignInParticipants = true, RequestTimeout = TimeSpan.FromMinutes(5) });

// Per operation. Supply a trusted project identifier, revision and capability list.
var request = new AccessRequest("reports", runId, "preview", ["read"], revision: revision)
{
    Attributes = System.Collections.Immutable.ImmutableDictionary<string, string>.Empty.Add("project", projectId)
};
using var lease = await coordinator.AuthorizeAsync(request, validateConnectionAsync, ct);
await lease.RequireAsync("read", ct);
```

Here `provider` implements `IAuthenticationProvider`, and `validateConnectionAsync` is a host-supplied `Func<AccessLease, CancellationToken, Task>`. In a separate authenticated operator handler, read `inbox.Pending` and pass the selected challenge's `Id` to `TryDecide`. `Context.RequestId` identifies the attempt and `GroupId` groups the UI; neither is a decision handle. Keep leases and credentials inside the trusted host.

## Verification gates for the original Orchestra adoption (0.2)

1. Extend Entra persistence with a host-controlled cache identity and a replaceable account-selection store. Validate with an existing SDK record and an injected credential. Keep token encryption and refresh with Azure.Identity.
2. Carry non-secret attribution through policy, review, credential renewal and audit. Provide per-participant visibility and cancellation during shared interactive sign-in, plus a validation callback before Ready. Test with concurrent callers, late joiners and revoked grants.
3. Support existing durable authorization state without weakening scope matching. Test rollback on interrupted import, restart, expiration and revocation.
4. Pack the SDK, exercise the downstream Orchestra host with those packages and its upgrade fixtures. Run the SDK's locked build, tests, consumer and CI before the trusted 0.2.0 release.
5. Validate Orchestra's published dependency graph, Portal, watchers, proxy, tests and package before the Orchestra 0.20.0 release.

## API notes

- With `ProtectedCacheDirectory` set, `EntraOptions.CacheNameFactory` can reproduce an existing **trusted** SDK cache name. Include the complete identity and target (including authority, client, tenant, redirect, endpoint and normalized scopes) and partition by application and user. Never take a cache name from a model or a request. The protected SDK token store is separate from `IEntraAccountStore`, which only selects the account; `FileEntraAccountStore` remains the default. A custom credential factory must preserve the SDK's silent-only and protected-storage options.
- `AccessRequest.Attributes` is immutable host metadata, visible in the journal and to reviewers. Use `ApprovalOptions.Scope` to include attributes that must be part of the authorization boundary. `AccessContext.Created`, `ParentRequestId` and `Capability` correlate independent renewal attempts. `AccessLease.AcquireCredentialAsync` is for a transport-owned **silent credential callback only**. It is account-bound, can run twice after an explicit sign-in and must not issue the business request. Use `GetTokenAsync` for ordinary clients.
- `new BoundTokenCredential(tokenSource, expectedAccountId)` enforces the reviewed account within the serialized acquisition, even if an earlier request changed the account while this one queued. An Azure SDK client must also be restricted to the exact intended endpoint.
- `AccessCoordinator.AuthorizeAsync(request, validate, ct)` runs optional validation with a provisional lease after approval and authentication. Discovery, pinning and final revalidation all count toward the admission deadline. Dispose or stop on cancellation, and expose the lease only after success. `CoordinationOptions.VerifyAccount` supports a host that can verify a credential without handing the token to the coordinator. Ordinary providers need no custom verifier.
- Set `CoordinationOptions.TrackSignInParticipants` to expose pending members through an `IGroupedSignInHandler` such as `AuthenticationInbox`. The default remains one challenge per shared interaction. Tracked members have distinct IDs, the same ephemeral `GroupId` and a `SigningInBy` label during interaction. A member may be denied before sign-in without denying siblings. `TryDecide` can bind provider cancellation to the operator and returns the interaction completion task. Permission to start sign-in does not approve any operation.
- For a single-owner existing database, use `SqliteJournal(directory, fileName, clock)` and run `ImportOnce` before serving requests. The host converts its own schema inside the transaction. `AddHistory` preserves sequence numbers, `AddMode` preserves policy provenance, and `AddUnboundGrant` keeps an imported grant inert. Only set `ImportedScope` if you can reproduce **all** original restrictions from trusted live data. Return null if they cannot be verified. The journal moves a proven rule into the current scope, retaining its ID and capping its lifetime at the original expiration. Use `RevokeWithAudit` for an atomic revocation and audit entry. Migrations are host code: back up the data directory first and avoid running old writers after a schema upgrade.

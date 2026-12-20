# Mofta7 first release: plan and acceptance criteria

Start from the MIT repository at `790919d`. Deliver the SDK in this repository. Orchestra is a reference consumer; the SDK has no workflow, agent, or server requirement. Use .NET 10 LTS. At each checkpoint review the public surface, trust boundaries, tests and remaining steps before proceeding.

## Evidence and design choices

- [Orchestra's inbox](https://github.com/MoaidHathot/Orchestra/blob/main/docs/authentication-inbox.md) demonstrates independent admission, explicit sign-in, scoped grants, single-flight prompts, token acquisition before dispatch, and revocation. Its workflow fingerprint, deadlines and 30-day rule are application choices.
- [Azure.Identity](https://learn.microsoft.com/dotnet/api/azure.identity.interactivebrowsercredentialoptions.disableautomaticauthentication) supports silent acquisition and explicit `AuthenticateAsync`. Use SDK-protected persistence only by opt-in, partitioned by application, identity configuration and target. Use [Duende IdentityModel](https://docs.duendesoftware.com/identitymodel/endpoints/token/) for OAuth client credentials.
- [GitHub Copilot SDK](https://github.com/github/copilot-sdk/blob/main/dotnet/README.md) accepts host tools. [MCP C#](https://github.com/modelcontextprotocol/csharp-sdk) accepts an authenticated HTTP transport. Keep credentials in the host; expose only named capabilities.
- [Microsoft's server guidance](https://learn.microsoft.com/microsoft-agent-365/tooling-servers-overview) lists the five workload-specific MCPs as legacy. Use [Work IQ MCP](https://learn.microsoft.com/microsoft-365/copilot/extensibility/work-iq/mcp/tool-reference) for the default experience, with [delegated permissions](https://learn.microsoft.com/microsoft-365/copilot/extensibility/work-iq/permissions). Document [legacy scopes](https://learn.microsoft.com/azure/foundry/agents/how-to/configure-user-delegation) separately. Test without relying on a Microsoft tenant or transmitting private data.
- [NuGet trusted publishing](https://learn.microsoft.com/nuget/nuget-org/trusted-publishing) needs the NuGet profile name, workflow **filename**, environment and OIDC. The publish job consumes the tested artifact from the same run; build, test and package execution use read-only permissions.

## Checkpoints

1. Foundation: provider-neutral, dependency-free token contracts, binding, refresh and opt-in caching; Entra and OAuth adapters. Test expiry, account changes, provider errors, persistence settings and cancellation.
2. Policy and coordination: independent approvals (deny/conditional/automatic/manual), optional memory, session, duration, absolute and until-revoked grants; pluggable scope, storage, review, audit. Test concurrency, separation of sign-in and approval, scope isolation and lease invalidation.
3. Operator experience: inbox, notifications, audit, optional SQLite and authenticated ASP.NET Core API/dashboard, composition helpers. Test stale replies, mode changes, restart, redaction and operator boundaries.
4. Transports and examples: HTTP, MCP discovery and guarded invocation, Copilot SDK agent for Calendar, M365 Copilot, Me, Mail, Teams and remote Work IQ; demonstrate an independently hosted broker. Test actual protocol traffic with synthetic data and exercise examples.
5. Distribution: guides, dependency review, pinned CI and `release.yml`/`nuget`, package inspection and clean consumer test. Run local and hosted builds and address findings.
6. Release: publish verified `Mofta7*` artifacts through trusted publishing on `main`. Verify NuGet results, record GitHub release and report any tenant-dependent validation limits.

## Review log

1. Core builds without package references. The review added exact scope validation on OAuth responses and rejected unsupported Azure proof-of-possession requests. Tests use a fake clock, an SDK credential double and real Duende requests against an in-memory handler. Central package versions and a .NET 10 SDK pin keep builds independent of the machine's default SDK.
2. All 18 tests pass after adding approval and coordination. Authorization checks also run at dispatch, a policy change can retire a lease, and the user-configurable scope cannot erase account, target, initiator or capability boundaries. Session grants are isolated from durable storage. Single-flight sign-in is per coordinator; use one per trust domain. Next: test the concrete inbox with concurrent decisions and storage recovery.
3. All 26 tests pass including an ASP.NET Core TestServer, temporary SQLite journal reopen, stale decisions, bulk mode, bounded notifications and authorization checks. The review tightened sign-in flight retirement and added a composed host restart test. The GitHub `nuget` environment is limited to the `main` branch. Validate dashboard interactions from a browser with a synthetic workload in checkpoint 4.

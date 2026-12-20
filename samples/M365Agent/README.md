# Microsoft 365 agent with GitHub Copilot SDK

A single-question console agent. The .NET host authenticates with Mofta7 and opens a remote MCP session, then gives the GitHub Copilot SDK only the selected host functions. Each function has a fixed workload, can run once and uses the original user question. The model never receives a Microsoft token or chooses an endpoint. Discovery is verified before the Copilot session starts.

## Prerequisites

1. .NET 10, an interactive terminal and a browser on the same machine. The [Copilot SDK](https://github.com/github/copilot-sdk/tree/main/dotnet) downloads its matching runtime on build.
2. For inference, a GitHub identity with Copilot access and an available model. Configure a supported [Copilot CLI authentication method](https://docs.github.com/en/copilot/how-tos/copilot-cli/set-up-copilot-cli/authenticate-copilot-cli). The sample uses the SDK's logged-in-user flow in an isolated runtime home. A `gh` login with Copilot access or a Copilot-compatible `COPILOT_GITHUB_TOKEN` supplied securely to the process may be needed if your normal login only exists in the CLI's default home. `--check` does not use inference or require GitHub credentials.
3. A Microsoft work or school account with the relevant licenses, a tenant that has [enabled Work IQ](https://learn.microsoft.com/microsoft-365/copilot/extensibility/work-iq/enable-work-iq), and your **own** Microsoft Entra public client registration. Add a Mobile and desktop applications redirect URI of `http://localhost/` (or set `MOFTA7_REDIRECT_URI` to your matching registered HTTP loopback URI). Use delegated permissions; no client secret.
4. Have a tenant administrator consent to the [Work IQ permissions](https://learn.microsoft.com/microsoft-365/copilot/extensibility/work-iq/permissions) for the selected workload(s). The endpoint is `https://workiq.svc.cloud.microsoft/mcp`. Public-cloud scopes are prefixed with `api://workiq.svc.cloud.microsoft/`.

| Workload | Host action | Delegated permission |
| --- | --- | --- |
| `me` (default) | `fetch` selected profile fields from `/me` | `WorkIQ.Read` |
| `calendar` | `fetch` up to ten calendar events | `WorkIQ.Read` |
| `mail` | `fetch` subject, sender and time of up to ten messages | `WorkIQ.Read` |
| `teams` | `fetch` metadata for up to ten chats | `WorkIQ.Read` |
| `m365-copilot` | `ask` the built-in Microsoft 365 Copilot the original question | `WorkIQAgent.Ask` |
| `workiq` | `retrieve` grounding content from remote Work IQ (preview) | `WorkIQAgent.Ask` |

`WorkIQAgent.Ask` is broad and can include write access. For read-only testing start with `me`, `calendar`, `mail` and `teams`. Review the [tool reference](https://learn.microsoft.com/microsoft-365/copilot/extensibility/work-iq/mcp/tool-reference) and tenant policy before using Copilot or retrieval. Questions and selected results are shared with GitHub Copilot for inference. Use a test account and data you are authorized to share.

## Run from the repository root

```powershell
$env:MOFTA7_TENANT_ID = '<tenant-guid>'
$env:MOFTA7_CLIENT_ID = '<public-client-guid>'
# Optional: $env:MOFTA7_MODEL = '<model available to your Copilot account>'
dotnet run --project samples/M365Agent -- --list
dotnet run --project samples/M365Agent -- me --check
dotnet run --project samples/M365Agent -- me,calendar,mail,teams
dotnet run --project samples/M365Agent -- workiq,m365-copilot --persist
dotnet run --project samples/M365Agent -- all --check
```

Try “Give me a short briefing from my calendar and recent message headers.” The model defaults to `claude-opus-4.8`. Choose an available model via `MOFTA7_MODEL`. The agent intentionally shows a small sample rather than enumerating every message, event or chat. The profile and scope names are configured in [Workloads.cs](Workloads.cs).

On first use, answer `y` to start sign-in and finish the Microsoft flow. Separately approve the exact tool set for this operation. `--check` performs sign-in if needed, access review and `tools/list` only. `--persist` enables the OS-protected SDK token cache with account-selection metadata under the current user's local application data directory, `Mofta7/M365Agent`. Run again with the same workload scopes to reuse the selection; each operation still receives independent review. The default cache is process-local. A missing OS keyring can prevent persistent sign-in.

## Compatibility only: separate Agent 365 servers

[Microsoft designates the five workload-specific servers as legacy](https://learn.microsoft.com/microsoft-agent-365/tooling-servers-overview). Use `--legacy` only to test an existing tenant integration. The host uses `https://agent365.svc.cloud.microsoft/agents/tenants/{tenantId}/servers/{serverId}`. The [delegated scope prefix](https://learn.microsoft.com/azure/foundry/agents/how-to/configure-user-delegation) is `api://ea9ffc3e-8a23-4a7d-836d-234d7c7565c1/`.

| Name | Server | Permission |
| --- | --- | --- |
| [calendar](https://learn.microsoft.com/microsoft-copilot-studio/mcp-calendar-tools) | `mcp_CalendarTools` | `McpServers.Calendar.All` |
| [m365-copilot](https://learn.microsoft.com/microsoft-copilot-studio/mcp-copilot-tools) | `mcp_M365Copilot` | `McpServers.CopilotMCP.All` |
| [me](https://learn.microsoft.com/microsoft-copilot-studio/mcp-user-tools) | `mcp_MeServer` | `McpServers.Me.All` |
| [mail](https://learn.microsoft.com/microsoft-copilot-studio/mcp-mail-tools) | `mcp_MailTools` | `McpServers.Mail.All` |
| [teams](https://learn.microsoft.com/microsoft-copilot-studio/mcp-teams-tools) | `mcp_TeamsServer` | `McpServers.Teams.All` |
| workiq | Hosted Work IQ as above | `WorkIQAgent.Ask` |

```sh
dotnet run --project samples/M365Agent -- all --legacy --check
```

Each distinct endpoint is admitted separately. Use the same account for every connection. Preview tool identifiers may vary. Confirm the tenant catalog; `MOFTA7_LEGACY_COPILOT_TOOL` can override the documented `Copilot Chat` label with your exact tool name. Discovery fails closed if a required name is missing. Admin consent, availability and workload-level policy are tenant specific. `--check` confirms discovery, not permission to perform every downstream operation.

## Fixture verification

`dotnet test tests/M365Agent.Tests` exercises all six mappings in both profiles using a synthetic identity and the official MCP HTTP transport with an in-memory responder. A separate integration test starts the pinned Copilot runtime, uses an OpenAI-compatible localhost model fixture, verifies the available tool list and checks the round trip of a unique structured result. It uses no production account or live tenant content.

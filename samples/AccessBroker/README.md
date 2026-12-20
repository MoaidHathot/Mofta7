# Local access broker and operator dashboard

Run a standalone HTTPS broker and call it from any HTTP client. The example exposes one operation, `POST /agent/profile`. The agent receives a display name; the broker owns authentication and all decisions. The default synthetic identity lets you exercise sign-in, approval, session grants, revocation, auto-approval and audit without a tenant or model.

Use .NET 10 and a trusted localhost HTTPS development certificate. Set two different temporary random passwords (at least 32 characters each) in a private terminal or secret manager. Use separate agent and operator values and keep the operator value out of the agent's environment. For example in PowerShell 7:

```powershell
dotnet dev-certs https --trust
$env:MOFTA7_OPERATOR_PASSWORD = Read-Host 'Operator test password' -MaskInput
$env:MOFTA7_AGENT_PASSWORD = Read-Host 'Agent test password' -MaskInput
dotnet run --project samples/AccessBroker
```

1. Open `https://localhost:7457/mofta7/` and authenticate as **operator** with the operator password.
2. In another terminal run `curl --user agent -X POST -H "X-Mofta7-Client: 1" https://localhost:7457/agent/profile`. On Windows use `curl.exe`. Enter the **agent** password when prompted. The client waits for up to five minutes.
3. Choose **Sign in** in the dashboard. In synthetic mode this selects a fixture identity. Then choose **Remember this session**. The client returns `{"displayName":"Sam Example"}`. Repeat the request, revoke the rule from **Saved rules**, and try denying the next request. Find the individual attempts in **Activity**.
4. Stop the broker with Ctrl+C. All settings, grants and history in this sample are in memory. Close the private browser session to discard cached HTTP authentication.

For a live profile lookup, configure the [M365Agent](../M365Agent) tenant and client environment variables, the default localhost redirect and delegated `WorkIQ.Read`. Run `dotnet run --project samples/AccessBroker -- --workiq`. The sample disables the bulk-approval switch in live mode. Microsoft sign-in starts on the broker's desktop. The client cannot choose the account, URL, MCP tool or fields returned.

This example is limited to one trusted machine and fixed client and operator roles. For a production service integrate your own authentication, authorization, isolation and secret management. See the [integration guide](../../docs/integration.md). The repository's [browser check](../../scripts/verify-dashboard.py) starts its own synthetic server on this port and closes it when finished.

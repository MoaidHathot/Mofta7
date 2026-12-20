using M365Agent;
using Microsoft.Extensions.AI;
using Mofta7;
using Mofta7.Coordination;
using Mofta7.Entra;
using Mofta7.Mcp;
using Mofta7.Policies;

if (args.Contains("--list") || args.Contains("--help"))
{
    Console.WriteLine("M365Agent [name[,name...]|all] [--check] [--persist] [--legacy]");
    Console.WriteLine("Workloads: " + string.Join(", ", Workloads.Names));
    Console.WriteLine("Default: me via remote Work IQ. --check verifies admission and discovery without inference.");
    return 0;
}

if (args.Any(a => a.StartsWith('-') && a is not ("--check" or "--persist" or "--legacy")) ||
    args.Count(a => !a.StartsWith('-')) > 1 ||
    !Guid.TryParse(Environment.GetEnvironmentVariable("MOFTA7_TENANT_ID"), out var tenant) ||
    !Guid.TryParse(Environment.GetEnvironmentVariable("MOFTA7_CLIENT_ID"), out var clientId))
{
    Console.Error.WriteLine("Use --help and set MOFTA7_TENANT_ID and MOFTA7_CLIENT_ID to your Entra application GUIDs.");
    return 2;
}

using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(15));
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
var check = args.Contains("--check");
var runId = Guid.NewGuid().ToString("N");
var opened = new Stack<(AccessLease Lease, AuthorizedMcpClient Client)>();
try
{
    var workloads = Workloads.Select(args.FirstOrDefault(a => !a.StartsWith('-')) ?? "me", tenant,
        args.Contains("--legacy"), Environment.GetEnvironmentVariable("MOFTA7_LEGACY_COPILOT_TOOL"));
    var identity = new EntraOptions(tenant, clientId, "Mofta7.M365Agent")
    {
        RedirectUri = new(Environment.GetEnvironmentVariable("MOFTA7_REDIRECT_URI") ?? "http://localhost/"),
        ProtectedCacheDirectory = args.Contains("--persist")
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Mofta7", "M365Agent") : null
    };
    if (Console.IsInputRedirected) throw new InvalidOperationException("Use an interactive terminal.");
    Console.WriteLine(check ? "Checking remote MCP discovery only." :
        "The question and selected Microsoft 365 results will be sent to GitHub Copilot. Ask only about data you can share.");
    if (workloads.Any(w => w.Name is "workiq" or "m365-copilot"))
        Console.WriteLine("Copilot permissions can include writes. Use an informational question and review the scopes below.");
    if (!check) Console.Write("Question: ");
    var question = check ? "" : await Console.In.ReadLineAsync(stop.Token);
    if (!check && string.IsNullOrWhiteSpace(question)) return 2;

    var tools = new List<AIFunction>();
    string? accountId = null;
    foreach (var group in workloads.GroupBy(w => w.Endpoint))
    {
        var target = Workloads.Target(group);
        var tokens = new TokenSource(new EntraProvider(target, identity));
        var signIn = new DelegateSignInHandler(async (c, ct) =>
            new(await Confirm($"Sign in to {c.Resource} with Microsoft?", ct), "terminal"));
        var reviewer = new DelegateReviewer(async (challenge, ct) =>
        {
            var c = challenge.Context;
            var allow = await Confirm($"Allow {c.Account!.DisplayName} to use {string.Join(", ", c.Capabilities)} for this question?", ct);
            return new(allow ? ApprovalDecision.AllowOnce : ApprovalDecision.Deny, "terminal");
        });
        var access = new AccessCoordinator(tokens, new(new() { Policy = ApprovalPolicy.EveryTime }, reviewer), signIn);
        var names = string.Join(", ", group.Select(w => w.Name));
        Console.WriteLine($"{names}: {target.Endpoint}\nDelegated scopes: {string.Join(", ", target.Scopes)}");
        var request = new AccessRequest("M365Agent", runId, names, group.Select(w => w.Tool), check ? "Verify discovery" : "Answer one question");
        var lease = await access.AuthorizeAsync(request, stop.Token);
        accountId ??= lease.Context.Account!.Id;
        if (accountId != lease.Context.Account!.Id)
        {
            lease.Dispose();
            throw new Mofta7Exception(AuthError.AccountChanged);
        }
        AuthorizedMcpClient mcp;
        try { mcp = await AuthorizedMcpClient.ConnectAsync(lease, cancellationToken: stop.Token); }
        catch { lease.Dispose(); throw; }
        opened.Push((lease, mcp));
        Console.WriteLine($"Verified: {string.Join(", ", mcp.Tools.Select(t => t.Name))}");
        foreach (var workload in group) tools.Add(CopilotAgent.Function(workload, mcp, question!, stop.Token));
    }
    if (!check)
    {
        var session = CopilotAgent.Session(tools, Environment.GetEnvironmentVariable("MOFTA7_MODEL") ?? "claude-opus-4.8");
        var answer = await CopilotAgent.AskAsync(session, question!, stop.Token);
        Console.WriteLine(string.Concat(answer.Where(c => !char.IsControl(c) || c is '\n' or '\t')));
    }
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex is Mofta7Exception auth ? $"{auth.Error} (provider: {auth.ProviderCode}, correlation: {auth.CorrelationId})"
        : $"Operation failed: {ex.GetType().Name}. Check sample configuration, sign-in and server availability.");
    return 1;
}
finally
{
    while (opened.TryPop(out var pair))
    {
        using (pair.Lease) await pair.Client.DisposeAsync();
    }
}

static async Task<bool> Confirm(string message, CancellationToken ct)
{
    Console.Write($"{message} [y/N] ");
    return string.Equals(await Console.In.ReadLineAsync(ct), "y", StringComparison.OrdinalIgnoreCase);
}

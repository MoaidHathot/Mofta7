using Mofta7;

namespace M365Agent;

/// <summary>Only the host selects the server, paths, scopes and arguments. No URL or free-form tool call from the model.</summary>
internal sealed record Workload(string Name, string Description, string Tool, string Scope, Uri Endpoint,
    Func<string, Dictionary<string, object?>> Arguments)
{
    public string FunctionName => "mofta7_" + Name.Replace('-', '_');
}

internal static class Workloads
{
    private static readonly Uri WorkIQ = new("https://workiq.svc.cloud.microsoft/mcp");
    private const string Read = "api://workiq.svc.cloud.microsoft/WorkIQ.Read";
    private const string Ask = "api://workiq.svc.cloud.microsoft/WorkIQAgent.Ask";
    private const string LegacyAudience = "api://ea9ffc3e-8a23-4a7d-836d-234d7c7565c1/McpServers.";
    public static readonly string[] Names = ["calendar", "m365-copilot", "me", "mail", "teams", "workiq"];

    public static Workload[] Select(string names, Guid tenant, bool legacy, string? copilotTool = null)
    {
        var selected = names == "all" ? Names : names.Split(',', StringSplitOptions.TrimEntries);
        if (selected.Any(name => !Names.Contains(name, StringComparer.Ordinal)))
            throw new ArgumentException("Unknown workload. Use --list for valid names.");
        return [.. selected.Distinct(StringComparer.Ordinal).Select(Resolve)];

        Workload Fetch(string name, string description, string path) => new(name, description, "fetch", Read, WorkIQ,
            q => new() { ["entityUrls"] = new[] { path }, ["query"] = q });

        Workload Legacy(string name, string description, string server, string permission, string tool,
            Func<string, Dictionary<string, object?>> arguments) => new(name, description, tool,
            LegacyAudience + permission + ".All", new($"https://agent365.svc.cloud.microsoft/agents/tenants/{tenant:D}/servers/{server}"), arguments);

        Workload Resolve(string name) => (legacy, name) switch
        {
            (_, "workiq") => new(name, "Find relevant content using Work IQ retrieval for the user's question.",
                "retrieve", Ask, WorkIQ, q => new() { ["query"] = q }),
            (false, "calendar") => Fetch(name, "Read a sample of my calendar events.", "/me/events?$select=subject,start,end&$top=10"),
            (false, "me") => Fetch(name, "Read my Microsoft 365 profile.", "/me?$select=displayName,jobTitle,mail"),
            (false, "mail") => Fetch(name, "Read my ten latest message headers.", "/me/messages?$select=subject,from,receivedDateTime&$top=10"),
            (false, "teams") => Fetch(name, "List up to ten of my Teams chats.", "/me/chats?$select=topic,chatType,lastUpdatedDateTime&$top=10"),
            (false, "m365-copilot") => new(name, "Ask Microsoft 365 Copilot the original question.",
                "ask", Ask, WorkIQ, q => new() { ["question"] = q }),
            (true, "calendar") => Legacy(name, "List calendar events.", "mcp_CalendarTools", "Calendar",
                "mcp_CalendarTools_graph_listEvents", _ => new() { ["top"] = 10 }),
            (true, "me") => Legacy(name, "Get my profile.", "mcp_MeServer", "Me", "mcp_graph_getMyProfile",
                _ => new() { ["select"] = "displayName,jobTitle,mail" }),
            (true, "teams") => Legacy(name, "List my Teams chats.", "mcp_TeamsServer", "Teams",
                "mcp_graph_chat_listChats", _ => new() { ["top"] = 10 }),
            (true, "mail") => Legacy(name, "Search mail for the user's query.", "mcp_MailTools", "Mail",
                "mcp_MailTools_graph_mail_searchMessages", q => new()
                {
                    ["requests"] = new[]
                    { new { entityTypes = new[] { "message" }, query = new { queryString = q }, from = 0, size = 10 } }
                }),
            (true, "m365-copilot") => Legacy(name, "Ask Microsoft 365 Copilot the original question.",
                "mcp_M365Copilot", "CopilotMCP", copilotTool ?? "Copilot Chat", q => new() { ["message"] = q }),
            _ => throw new ArgumentOutOfRangeException(nameof(name))
        };
    }

    public static TokenTarget Target(IGrouping<Uri, Workload> group) =>
        new(group.Key == WorkIQ ? "workiq" : group.First().Name, group.Key, group.Select(w => w.Scope));
}

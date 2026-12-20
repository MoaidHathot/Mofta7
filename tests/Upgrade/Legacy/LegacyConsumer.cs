using Mofta7;
using Mofta7.Coordination;
using Mofta7.Http;
using Mofta7.Inbox;
using Mofta7.Policies;
using Mofta7.Sqlite;

// Compile once against the released 0.2.0 assemblies. The new host calls the same binary.
public static class LegacyConsumer
{
    public static async Task Main(string[] args)
    {
        var directory = args.Single();
        var grant = await ExerciseAsync(directory, null);
        File.WriteAllText(Path.Combine(directory, "grant"), grant.ToString());
        var assemblies = new[] { typeof(BearerHandler).Assembly, typeof(ApprovalGate).Assembly,
            typeof(AccessLease).Assembly, typeof(AuthenticationInbox).Assembly };
        foreach (var assembly in assemblies)
            File.WriteAllLines(Path.Combine(directory, assembly.GetName().Name + ".types"),
                assembly.GetExportedTypes().Select(t => t.FullName!).Order(StringComparer.Ordinal));
    }

    public static async Task<Guid> ExerciseAsync(string directory, Guid? previous)
    {
        using var db = new SqliteJournal(directory);
        using var inbox = new AuthenticationInbox(new() { AllowAutoApproval = true }, db, db);
        var gate = new ApprovalGate(new() { Remember = RememberPolicy.For(TimeSpan.FromHours(2)) }, inbox, db);
        var service = new AccessCoordinator(new(new Identity()), gate, inbox, db);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var attempt = service.AuthorizeAsync(new("app", previous == null ? "old" : "new", "preview", ["read"], revision: "v1"), stop.Token);
        if (previous == null && !inbox.Decide(inbox.Pending.Single().Id, InboxDecision.Remember, "operator"))
            throw new InvalidOperationException("Approval failed");
        using var lease = await attempt;
        using var transport = new BearerHandler(lease);
        await lease.RequireAsync("read");
        var id = lease.Permit!.Grant!.Id;
        if (previous == null) await inbox.SetAutoApproveAsync(true, "operator");
        else
        {
            if (!inbox.AutoApprove || id != previous || lease.Permit.Decision != ApprovalDecision.SavedGrant ||
                !(await db.ReadAsync()).Any(r => r.Event.Stage == AccessStage.Ready && r.Event.Context?.OperationId == "old"))
                throw new InvalidOperationException("Lost 0.2.0 grant, mode or audit");
            if (!await gate.RevokeAsync(id)) throw new InvalidOperationException("Grant missing");
            try { await lease.RequireAsync("read"); throw new InvalidOperationException("Revocation ignored"); }
            catch (Mofta7Exception ex) when (ex.Error == AuthError.Revoked) { }
        }
        return id;
    }

    private sealed class Identity : IAuthenticationProvider
    {
        public TokenTarget Target { get; } = new("resource", new("https://example.invalid/resource"), ["read"]);
        public string Partition => "upgrade";
        public ValueTask<Account?> GetAccountAsync(CancellationToken ct) => ValueTask.FromResult<Account?>(new("fixture"));
        public ValueTask<BearerToken> AcquireSilentAsync(Account account, CancellationToken ct) =>
            ValueTask.FromResult(new BearerToken("fixture", DateTimeOffset.UtcNow.AddMinutes(5), account.Id));
    }
}

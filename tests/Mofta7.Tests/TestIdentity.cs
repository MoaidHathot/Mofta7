using Microsoft.Extensions.Time.Testing;

namespace Mofta7.Tests;

internal sealed class TestIdentity : IInteractiveProvider
{
    public TokenTarget Target { get; init; } = new("test", new Uri("https://example.test/mcp"), ["read"]);
    public string Partition { get; init; } = "provider";
    public FakeTimeProvider Clock { get; } = new(DateTimeOffset.UtcNow);
    public Account? Current { get; set; } = new("p1", "First");
    public bool Expired { get; set; }
    public int Acquisitions;
    public int Interactions;
    public Func<CancellationToken, Task>? DuringSignIn { get; set; }
    public Func<CancellationToken, Task>? DuringAcquire { get; set; }
    public TimeSpan Lifetime { get; set; } = TimeSpan.FromMinutes(5);

    public ValueTask<Account?> GetAccountAsync(CancellationToken ct) => ValueTask.FromResult(Current);

    public async ValueTask<BearerToken> AcquireSilentAsync(Account account, CancellationToken ct)
    {
        var n = Interlocked.Increment(ref Acquisitions);
        if (DuringAcquire != null) await DuringAcquire(ct);
        if (Expired) throw new Mofta7Exception(AuthError.InteractionRequired);
        return new($"synthetic-{n}", Clock.GetUtcNow() + Lifetime, account.Id);
    }

    public async ValueTask<Account> SignInAsync(CancellationToken ct)
    {
        Interlocked.Increment(ref Interactions);
        if (DuringSignIn != null) await DuringSignIn(ct);
        ct.ThrowIfCancellationRequested();
        Expired = false;
        return Current ??= new("p1", "First");
    }
}

internal sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => send(request, token);
}

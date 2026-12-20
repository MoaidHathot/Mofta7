using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Mofta7.Coordination;
using Mofta7.Entra;
using Mofta7.Inbox;
using Mofta7.OAuth;
using Mofta7.Policies;
using Mofta7.Sqlite;

namespace Mofta7;

/// <summary>Convenience assembly for a single operator domain. Dependencies and providers are owned by the DI container.</summary>
public static class Mofta7Registration
{
    public static Mofta7Builder AddMofta7(this IServiceCollection services)
    {
        if (services.Any(d => d.ServiceType == typeof(Mofta7Client)))
            throw new InvalidOperationException("Use a single AddMofta7() builder with multiple named targets.");
        return new Mofta7Builder(services);
    }
}

public sealed class Mofta7Builder
{
    private string? _directory;
    private TimeSpan? _refreshBefore;
    private ApprovalOptions? _approvals;
    private CoordinationOptions _coordination = new();
    private bool _audit;
    private bool _persistMode;
    private readonly IServiceCollection _services;

    internal Mofta7Builder(IServiceCollection services)
    {
        _services = services;
        services.TryAddSingleton<TimeProvider>(s => _coordination.Clock);
        services.AddSingleton(s => new Mofta7Client(s.GetServices<IAuthenticationProvider>(),
            s.GetService<ITokenCache>(), _refreshBefore, s.GetService<ApprovalGate>(), s.GetService<ISignInHandler>(),
            ResolveAudit(s), _coordination with { Clock = s.GetRequiredService<TimeProvider>() }));
        services.AddSingleton(s => s.GetRequiredService<Mofta7Client>().Tokens());
        services.AddSingleton(s => s.GetRequiredService<Mofta7Client>().Access());
    }

    public Mofta7Builder AddProvider(Func<IServiceProvider, IAuthenticationProvider> provider)
    {
        _services.AddSingleton(provider);
        return this;
    }

    public Mofta7Builder AddEntra(TokenTarget target, EntraOptions options) =>
        AddProvider(_ => new EntraProvider(target, options with
        {
            ProtectedCacheDirectory = options.ProtectedCacheDirectory ?? _directory
        }));

    public Mofta7Builder AddClientCredentials(TokenTarget target, Uri tokenEndpoint, string clientId,
        Func<CancellationToken, ValueTask<string>> secret, string application) =>
        AddProvider(s => new ClientCredentialsProvider(target, tokenEndpoint, clientId, secret, application,
            s.GetRequiredService<TimeProvider>()));

    /// <summary>Enable Azure.Identity protected persistence for Entra registrations. The directory stores account selection metadata.</summary>
    public Mofta7Builder UseProtectedTokenCache(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _directory = directory;
        return this;
    }

    public Mofta7Builder UseMemoryTokenCache(TimeSpan? refreshBefore = null) =>
        UseTokenCache(_ => new MemoryTokenCache(), refreshBefore);

    public Mofta7Builder UseTokenCache(Func<IServiceProvider, ITokenCache> factory, TimeSpan? refreshBefore = null)
    {
        _services.AddSingleton(factory);
        _refreshBefore = refreshBefore;
        return this;
    }

    public Mofta7Builder ConfigureCoordination(CoordinationOptions options)
    {
        _coordination = options;
        return this;
    }

    public Mofta7Builder AddApprovals(ApprovalOptions? options = null)
    {
        _approvals = options ?? new();
        _services.TryAddSingleton(s => new ApprovalGate(_approvals, s.GetService<IApprovalReviewer>(),
            s.GetService<IApprovalStore>() ?? s.GetService<SqliteJournal>(), s.GetRequiredService<TimeProvider>()));
        return this;
    }

    public Mofta7Builder AddInbox(InboxOptions? options = null, bool handleSignIn = true)
    {
        if (_approvals == null) AddApprovals();
        _services.AddSingleton(s => new AuthenticationInbox((options ?? new()) with { Clock = s.GetRequiredService<TimeProvider>() },
            s.GetService<IApprovalModeStore>() ?? (_persistMode ? s.GetService<SqliteJournal>() : null),
            ResolveAudit(s), s.GetServices<INotificationSink>()));
        _services.TryAddSingleton<IApprovalReviewer>(s => s.GetRequiredService<AuthenticationInbox>());
        if (handleSignIn) _services.TryAddSingleton<ISignInHandler>(s => s.GetRequiredService<AuthenticationInbox>());
        _services.AddSingleton(s => new InboxOperations(s.GetRequiredService<AuthenticationInbox>(),
            s.GetRequiredService<ApprovalGate>(), ResolveHistory(s), ResolveAudit(s), s.GetRequiredService<TimeProvider>()));
        return this;
    }

    public Mofta7Builder AddSqliteStore(string directory, bool persistAutoApproval = false)
    {
        _persistMode = persistAutoApproval;
        _services.AddSingleton(s => new SqliteJournal(directory, s.GetRequiredService<TimeProvider>()));
        return this;
    }

    public Mofta7Builder AddWebhookNotifications(Uri destination, int capacity = 128)
    {
        _services.AddSingleton<INotificationSink>(_ => new WebhookNotifications(destination, capacity));
        return this;
    }

    public Mofta7Builder AddTelemetry()
    {
        _services.AddSingleton<IAuditSink, AccessTelemetry>();
        return this;
    }

    /// <summary>Enable history. Uses a registered IAuditLog, the SQLite journal, or a bounded memory log, in that order.</summary>
    public Mofta7Builder AddAudit(int memoryCapacity = 1024)
    {
        _audit = true;
        _services.TryAddSingleton(_ => new MemoryAuditLog(memoryCapacity));
        return this;
    }

    private IAuditLog? ResolveHistory(IServiceProvider s) => s.GetService<IAuditLog>() ??
        (_audit ? (IAuditLog?)s.GetService<SqliteJournal>() ?? s.GetRequiredService<MemoryAuditLog>() : null);

    private IAuditSink? ResolveAudit(IServiceProvider s)
    {
        var sinks = s.GetServices<IAuditSink>().ToList();
        if (ResolveHistory(s) is { } history && !sinks.Contains(history)) sinks.Insert(0, history);
        return sinks.Count switch { 0 => null, 1 => sinks[0], _ => new CompositeAuditSink([.. sinks]) };
    }
}

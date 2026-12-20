using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Mofta7.Coordination;
using Mofta7.Inbox;
using Mofta7.Policies;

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

public sealed class Mofta7Builder : IProviderBuilder<Mofta7Builder>
{
    private string? _directory;
    string? IProviderBuilder<Mofta7Builder>.ProtectedCacheDirectory => _directory;
    private TimeSpan? _refreshBefore;
    private ApprovalOptions? _approvals;
    private CoordinationOptions _coordination = new();
    private bool _audit;
    private Func<IServiceProvider, IApprovalStore>? _grants;
    private Func<IServiceProvider, IApprovalModeStore>? _mode;
    private Func<IServiceProvider, IAuditLog>? _history;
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

    /// <summary>Set the default directory for providers supporting OS-protected token persistence.</summary>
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
            s.GetService<IApprovalStore>() ?? _grants?.Invoke(s), s.GetRequiredService<TimeProvider>()));
        return this;
    }

    public Mofta7Builder AddInbox(InboxOptions? options = null, bool handleSignIn = true)
    {
        if (_approvals == null) AddApprovals();
        _services.AddSingleton(s => new AuthenticationInbox((options ?? new()) with { Clock = s.GetRequiredService<TimeProvider>() },
            s.GetService<IApprovalModeStore>() ?? _mode?.Invoke(s),
            ResolveAudit(s), s.GetServices<INotificationSink>()));
        _services.TryAddSingleton<IApprovalReviewer>(s => s.GetRequiredService<AuthenticationInbox>());
        if (handleSignIn) _services.TryAddSingleton<ISignInHandler>(s => s.GetRequiredService<AuthenticationInbox>());
        _services.AddSingleton(s => new InboxOperations(s.GetRequiredService<AuthenticationInbox>(),
            s.GetRequiredService<ApprovalGate>(), ResolveHistory(s), ResolveAudit(s), s.GetRequiredService<TimeProvider>()));
        return this;
    }

    /// <summary>Register one container-owned journal. Explicit service overrides take precedence.
    /// History still requires AddAudit and persisting the operator's mode is separately opt-in.</summary>
    public Mofta7Builder AddJournal<TJournal>(Func<IServiceProvider, TJournal> factory, bool persistAutoApproval = false)
        where TJournal : class, IApprovalStore, IApprovalModeStore, IAuditLog
    {
        _services.AddSingleton(factory);
        // Resolve the same singleton for each role, without registering multiple disposable aliases.
        Func<IServiceProvider, TJournal> resolve = static s => s.GetRequiredService<TJournal>();
        _grants = resolve;
        _history = resolve;
        _mode = persistAutoApproval ? resolve : null;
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

    /// <summary>Enable history. Uses a registered IAuditLog, the configured journal, or a bounded memory log, in that order.</summary>
    public Mofta7Builder AddAudit(int memoryCapacity = 1024)
    {
        _audit = true;
        _services.TryAddSingleton(_ => new MemoryAuditLog(memoryCapacity));
        return this;
    }

    private IAuditLog? ResolveHistory(IServiceProvider s) => s.GetService<IAuditLog>() ??
        (_audit ? _history?.Invoke(s) ?? s.GetRequiredService<MemoryAuditLog>() : null);

    private IAuditSink? ResolveAudit(IServiceProvider s)
    {
        var sinks = s.GetServices<IAuditSink>().ToList();
        if (ResolveHistory(s) is { } history && !sinks.Contains(history)) sinks.Insert(0, history);
        return sinks.Count switch { 0 => null, 1 => sinks[0], _ => new CompositeAuditSink([.. sinks]) };
    }
}

using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Mofta7.Coordination;

/// <summary>Optional OpenTelemetry-compatible metrics and activities. Only bounded enum labels are emitted.</summary>
public sealed class AccessTelemetry : IAuditSink, IDisposable
{
    public const string InstrumentationName = "Mofta7";
    private readonly ActivitySource _activities = new(InstrumentationName);
    private readonly Meter _meter = new(InstrumentationName);
    private readonly Counter<long> _transitions;

    public AccessTelemetry() => _transitions = _meter.CreateCounter<long>("mofta7.access.transitions");

    public ValueTask WriteAsync(AuditEvent entry, CancellationToken cancellationToken)
    {
        TagList tags = new()
        {
            { "mofta7.stage", entry.Stage.ToString() },
            { "mofta7.decision", entry.Decision?.ToString() },
            { "mofta7.error", entry.Error?.ToString() }
        };
        _transitions.Add(1, tags);
        using var activity = _activities.StartActivity("mofta7.access", ActivityKind.Internal, default(ActivityContext), tags);
        if (entry.Stage == AccessStage.Failed) activity?.SetStatus(ActivityStatusCode.Error);
        return ValueTask.CompletedTask;
    }

    public void Dispose()
    {
        _meter.Dispose();
        _activities.Dispose();
    }
}

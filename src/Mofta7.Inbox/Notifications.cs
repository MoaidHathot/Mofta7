using System.Net.Http.Json;
using System.Threading.Channels;

namespace Mofta7.Inbox;

/// <summary>A non-authorizing hint to refresh the inbox. No credentials, user data or URLs.</summary>
public sealed record InboxNotice(Guid Id, ChallengeKind Kind, DateTimeOffset Created);

public interface INotificationSink
{
    /// <summary>Nonblocking delivery. Return false if the notification could not be enqueued.</summary>
    bool TryNotify(InboxNotice notice);
}

public sealed class NotificationChannel : INotificationSink
{
    private readonly Channel<InboxNotice> _queue;
    public NotificationChannel(int capacity = 128) => _queue = Channel.CreateBounded<InboxNotice>(capacity);
    public ChannelReader<InboxNotice> Reader => _queue.Reader;
    public bool TryNotify(InboxNotice notice) => _queue.Writer.TryWrite(notice);
}

/// <summary>Bounded, best-effort webhook delivery. Never follows redirects. Dispose with the host.</summary>
public sealed class WebhookNotifications : INotificationSink, IAsyncDisposable
{
    private readonly NotificationChannel _queue;
    private readonly HttpClient _client;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _worker;
    private long _failures;

    public WebhookNotifications(Uri destination, int capacity = 128) : this(destination,
        new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false }, capacity)
    { }

    internal WebhookNotifications(Uri destination, HttpMessageHandler handler, int capacity)
    {
        if (!destination.IsAbsoluteUri || destination.Scheme != Uri.UriSchemeHttps || destination.UserInfo.Length > 0 ||
            destination.Fragment.Length > 0) throw new ArgumentException("Use an HTTPS receiver.", nameof(destination));
        _queue = new(capacity);
        _client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };
        _worker = DeliverAsync(destination, _stop.Token);
    }

    public long FailedCount => Interlocked.Read(ref _failures);

    public bool TryNotify(InboxNotice notice)
    {
        if (!_stop.IsCancellationRequested && _queue.TryNotify(notice)) return true;
        Interlocked.Increment(ref _failures);
        return false;
    }

    private async Task DeliverAsync(Uri destination, CancellationToken ct)
    {
        try
        {
            await foreach (var notice in _queue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Post, destination)
                    { Content = JsonContent.Create(new { notice.Id, Kind = notice.Kind.ToString(), notice.Created }) };
                    using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                    if (!response.IsSuccessStatusCode) Interlocked.Increment(ref _failures);
                }
                catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException)
                { Interlocked.Increment(ref _failures); }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        await _worker.ConfigureAwait(false);
        _client.Dispose();
        _stop.Dispose();
    }
}

using System.Threading.Channels;
using Hostlight.Domain;

namespace Hostlight.Query;

/// <summary>
/// In-process fan-out of freshly stored log records to live-tail subscribers (ADR-018).
/// Ingestion publishes after the durable ClickHouse write, so tail shows exactly what
/// search will find. Each subscriber has a bounded queue; a slow reader loses records
/// (counted and reported to it) instead of slowing ingestion down.
/// </summary>
public sealed class LogTailHub : ILogFeed
{
    public const int DefaultMaxSubscribers = 32;
    public const int QueueCapacity = 5_000;

    private readonly Lock _gate = new();
    private readonly int _maxSubscribers;
    private Subscription[] _subscribers = [];

    public LogTailHub() : this(DefaultMaxSubscribers) { }

    public LogTailHub(int maxSubscribers) => _maxSubscribers = maxSubscribers;

    public int SubscriberCount => Volatile.Read(ref _subscribers).Length;

    /// <summary>Returns null when the subscriber limit is reached.</summary>
    public Subscription? Subscribe(string tenant, LogFilter filter)
    {
        lock (_gate)
        {
            if (_subscribers.Length >= _maxSubscribers)
            {
                return null;
            }
            var s = new Subscription(this, tenant, filter);
            _subscribers = [.. _subscribers, s];
            return s;
        }
    }

    public void Publish(IReadOnlyList<LogRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var subs = Volatile.Read(ref _subscribers);
        if (subs.Length == 0)
        {
            return;
        }
        // Rows arrive newest-last within a batch only if the sender ordered them; tail sorts per flush.
        foreach (var s in subs)
        {
            foreach (var row in rows)
            {
                if (string.Equals(row.TenantId, s.Tenant, StringComparison.Ordinal) && s.Filter.Matches(row) && !s.Writer.TryWrite(row))
                {
                    Interlocked.Increment(ref s.DroppedCount);
                }
            }
        }
    }

    private void Remove(Subscription s)
    {
        lock (_gate)
        {
            _subscribers = [.. _subscribers.Where(x => !ReferenceEquals(x, s))];
        }
    }

    public sealed class Subscription : IDisposable
    {
        private readonly LogTailHub _hub;
        private readonly Channel<LogRow> _channel = Channel.CreateBounded<LogRow>(
            new BoundedChannelOptions(QueueCapacity) { FullMode = BoundedChannelFullMode.Wait, SingleReader = true });
        internal long DroppedCount;

        internal Subscription(LogTailHub hub, string tenant, LogFilter filter)
        {
            _hub = hub;
            Tenant = tenant;
            Filter = filter;
        }

        public string Tenant { get; }
        public LogFilter Filter { get; }
        internal ChannelWriter<LogRow> Writer => _channel.Writer;
        public ChannelReader<LogRow> Reader => _channel.Reader;
        /// <summary>Records that matched but were dropped because this subscriber fell behind.</summary>
        public long Dropped => Interlocked.Read(ref DroppedCount);

        public void Dispose()
        {
            _hub.Remove(this);
            _channel.Writer.TryComplete();
        }
    }
}

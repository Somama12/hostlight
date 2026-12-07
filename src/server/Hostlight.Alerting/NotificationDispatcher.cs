using System.Text.Json;
using Hostlight.Storage.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Hostlight.Alerting;

/// <summary>
/// Sends outbox rows (notification_deliveries). Rows are claimed with
/// <c>FOR UPDATE SKIP LOCKED</c> and a 2-minute lease, so several server instances never send
/// the same row at the same time, and a crash mid-send only causes a retry (at-least-once).
/// Failures back off exponentially (30 s doubling, capped at 1 h) and give up after
/// <see cref="AlertingOptions.MaxDeliveryAttempts"/>; failed rows stay visible in the UI.
/// <para>
/// Each channel is a FIFO queue: a row is not claimed while an older row for the same channel is still
/// pending but not due (in backoff or leased by another pass). Otherwise a "resolved" created after a
/// failed "firing" would be sent first, and the receiver would end up showing a resolved alert as firing.
/// </para>
/// </summary>
public sealed class NotificationDispatcher(IServiceScopeFactory scopes, TimeProvider time, IOptions<AlertingOptions> options, DispatchSignal signal,
    ILogger<NotificationDispatcher> logger) : BackgroundService
{
    public const int BatchSize = 20;
    /// <summary>Channels sent to at the same time in one pass.</summary>
    public const int MaxParallelChannels = 8;
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled)
        {
            return;
        }
        var interval = TimeSpan.FromSeconds(Math.Clamp(options.Value.DispatchIntervalSeconds, 1, 300));
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                while (await DispatchOnceAsync(stoppingToken).ConfigureAwait(false) == BatchSize)
                {
                    // Full batch: more may be due.
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (AlertEvaluator.IsTransient(ex))
            {
                logger.LogWarning("Notification dispatch skipped: {Message}", ex.Message);
            }
#pragma warning disable CA1031 // The loop must survive any single failed pass.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                logger.LogError(ex, "Notification dispatch failed");
            }
            try
            {
                await signal.WaitAsync(interval, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>Sends due notifications once; returns how many rows were claimed.</summary>
    public async Task<int> DispatchOnceAsync(CancellationToken ct = default)
    {
        var now = time.GetUtcNow();
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HostlightDbContext>();
        var sender = scope.ServiceProvider.GetRequiredService<INotificationSender>();
        var box = scope.ServiceProvider.GetRequiredService<SecretBox>();
        var lease = now + Lease;

        var claimed = await db.NotificationDeliveries.FromSql($"""
            UPDATE notification_deliveries SET next_attempt_at = {lease}, attempts = attempts + 1
            WHERE id IN (
                SELECT d.id FROM notification_deliveries d
                WHERE d.status = 'pending' AND d.next_attempt_at <= {now}
                    AND NOT EXISTS (
                        SELECT 1 FROM notification_deliveries o
                        WHERE o.channel_id = d.channel_id AND o.status = 'pending' AND o.next_attempt_at > {now}
                            AND (o.created_at, o.id) < (d.created_at, d.id))
                ORDER BY d.next_attempt_at, d.id
                LIMIT {BatchSize}
                FOR UPDATE OF d SKIP LOCKED)
            RETURNING *
            """).AsNoTracking().ToListAsync(ct).ConfigureAwait(false);
        if (claimed.Count == 0)
        {
            return 0;
        }
        var channelIds = claimed.Select(d => d.ChannelId).Distinct().ToList();
        var channels = await db.NotificationChannels.AsNoTracking().Where(c => channelIds.Contains(c.Id)).ToDictionaryAsync(c => c.Id, ct).ConfigureAwait(false);

        // Channels are sent to in parallel, so one endpoint that hangs until its timeout does not
        // hold up the others. Within a channel rows go one at a time, oldest first, so a "resolved"
        // never overtakes its "firing" in the same pass. Database writes stay sequential afterwards (one DbContext).
        var ordered = claimed.OrderBy(d => d.CreatedAt).ThenBy(d => d.Id).ToList();
        var errors = new string?[ordered.Count];
        var skipped = new bool[ordered.Count];
        using var gate = new SemaphoreSlim(MaxParallelChannels);
        await Task.WhenAll(ordered.Select((d, i) => (d, i)).GroupBy(x => x.d.ChannelId).Select(async group =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                string? failed = null;
                foreach (var (d, i) in group)
                {
                    // After a failure the rest of this channel's rows wait for the next try, so a
                    // hanging endpoint costs one timeout per pass and the pass stays inside the lease.
                    if (failed is null)
                    {
                        errors[i] = failed = await SendOneAsync(d, channels, sender, box, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        errors[i] = $"Not sent: an earlier notification to this channel failed: {failed}";
                        skipped[i] = true;
                    }
                }
            }
            finally
            {
                gate.Release();
            }
        })).ConfigureAwait(false);

        var retryAt = new Dictionary<Guid, DateTimeOffset>();
        for (var i = 0; i < ordered.Count; i++)
        {
            var d = ordered[i];
            var error = errors[i];
            var done = time.GetUtcNow();
            if (skipped[i])
            {
                // Never tried: give the attempt back and wait for the failed row ahead of it, in order.
                var at = retryAt.GetValueOrDefault(d.ChannelId, done);
                await db.NotificationDeliveries.Where(x => x.Id == d.Id).ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.Attempts, x => x.Attempts - 1)
                    .SetProperty(x => x.NextAttemptAt, at)
                    .SetProperty(x => x.LastError, error), ct).ConfigureAwait(false);
                continue;
            }
            if (error is null)
            {
                await db.NotificationDeliveries.Where(x => x.Id == d.Id).ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.Status, DeliveryStatus.Sent).SetProperty(x => x.SentAt, done).SetProperty(x => x.LastError, (string?)null), ct)
                    .ConfigureAwait(false);
                continue;
            }
            var giveUp = d.Attempts >= options.Value.MaxDeliveryAttempts;
            var next = done + Backoff(d.Attempts);
            retryAt[d.ChannelId] = giveUp ? done : next;
            if (error.Length > 1000)
            {
                error = error[..1000];
            }
            await db.NotificationDeliveries.Where(x => x.Id == d.Id).ExecuteUpdateAsync(s => s
                .SetProperty(x => x.Status, giveUp ? DeliveryStatus.Failed : DeliveryStatus.Pending)
                .SetProperty(x => x.NextAttemptAt, next)
                .SetProperty(x => x.LastError, error), ct).ConfigureAwait(false);
            logger.LogWarning("Notification {DeliveryId} to channel {ChannelId} failed (attempt {Attempt}{GiveUp}): {Error}", d.Id, d.ChannelId, d.Attempts,
                giveUp ? ", giving up" : "", error);
        }
        return claimed.Count;
    }

    private static async Task<string?> SendOneAsync(NotificationDelivery d, Dictionary<Guid, NotificationChannel> channels, INotificationSender sender,
        SecretBox box, CancellationToken ct)
    {
        try
        {
            if (!channels.TryGetValue(d.ChannelId, out var ch))
            {
                throw new NotificationException("The channel no longer exists.");
            }
            if (!ch.Enabled)
            {
                throw new NotificationException("The channel is turned off.");
            }
            var config = JsonSerializer.Deserialize<ChannelConfig>(box.Unprotect(ch.Config), AlertJson.Options)!;
            var message = JsonSerializer.Deserialize<AlertMessage>(d.Payload, AlertJson.Options)!;
            await sender.SendAsync(ch.Type, config, message, ct).ConfigureAwait(false);
            return null;
        }
        catch (Exception ex) when (ex is NotificationException or InvalidOperationException or FormatException or JsonException)
        {
            return ex.Message;
        }
    }

    /// <summary>30 s after the first failure, doubling, at most 1 h.</summary>
    public static TimeSpan Backoff(int attempts) =>
        TimeSpan.FromSeconds(Math.Min(3600, 30 * Math.Pow(2, Math.Max(0, attempts - 1))));
}

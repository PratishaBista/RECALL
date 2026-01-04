using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using RaindropReminder.Core.Data;
using RaindropReminder.Core.Domain;

namespace RaindropReminder.Core.Push;

/// <summary>
/// Works off the delivery outbox. A row is leased before it is sent, so it is never sent by two workers at once. If a
/// worker dies between sending and recording the result the message goes out again; its topic and notification tag make
/// the repeat replace the original instead of appearing twice.
/// </summary>
public class DeliveryDispatcher(
    AppDbContext db, PushSubscriptions subscriptions, IPushSender sender, TimeProvider clock, ILogger<DeliveryDispatcher> logger)
{
    private const int BatchSize = 20;
    private const int MaxAttempts = 8;
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);

    public async Task<bool> ProcessBatchAsync(CancellationToken ct)
    {
        db.ChangeTracker.Clear();
        var now = clock.GetUtcNow();

        await db.PushDeliveries
            .Where(d => (d.Status == DeliveryStatus.Pending || d.Status == DeliveryStatus.Sending)
                && d.NextAttemptAt <= now && d.ExpiresAt <= now)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, DeliveryStatus.Cancelled), ct);

        var claimed = await db.Database.SqlQuery<Guid>($"""
            UPDATE push_deliveries SET status = 'Sending', attempts = attempts + 1, next_attempt_at = {now + Lease}
            WHERE id IN (
                SELECT id FROM push_deliveries
                WHERE status IN ('Pending', 'Sending') AND next_attempt_at <= {now}
                ORDER BY next_attempt_at
                LIMIT {BatchSize}
                FOR UPDATE SKIP LOCKED)
            RETURNING id AS "Value"
            """).ToListAsync(ct);
        if (claimed.Count == 0) return false;

        var deliveries = await db.PushDeliveries.AsNoTracking()
            .Where(d => claimed.Contains(d.Id))
            .Include(d => d.Subscription)
            .Include(d => d.Reminder).ThenInclude(r => r.Bookmark)
            .ToListAsync(ct);

        // Sent in parallel because one slow push service should not hold up the others; recorded one by one because a
        // DbContext is not thread-safe.
        var results = await Task.WhenAll(deliveries.Select(async d => (Delivery: d, Result: await SendAsync(d, now, ct))));
        foreach (var (delivery, result) in results) await RecordAsync(delivery, result);
        return true;
    }

    private async Task<PushResult> SendAsync(PushDelivery delivery, DateTimeOffset now, CancellationToken ct)
    {
        var target = subscriptions.Read(delivery.Subscription);
        if (target is null) return new(PushOutcome.Gone, "Subscription can no longer be decrypted.");
        try
        {
            return await sender.SendAsync(
                target, PushPayload.For(delivery.Reminder).ToBytes(), delivery.ExpiresAt - now, delivery.ReminderId.ToString("N"), ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // One malformed message must not take the rest of the batch down with it.
            logger.LogError(e, "Building delivery {DeliveryId} failed", delivery.Id);
            return new(PushOutcome.Rejected, "The message could not be built.");
        }
    }

    private async Task RecordAsync(PushDelivery delivery, PushResult result)
    {
        if (result.Outcome == PushOutcome.Gone)
        {
            logger.LogInformation("Removing expired push subscription {SubscriptionId}", delivery.SubscriptionId);
            await subscriptions.DeleteAsync(delivery.SubscriptionId, CancellationToken.None);
            return;
        }

        var status = result.Outcome switch
        {
            PushOutcome.Accepted => DeliveryStatus.Sent,
            PushOutcome.Retry when delivery.Attempts < MaxAttempts => DeliveryStatus.Pending,
            _ => DeliveryStatus.Failed,
        };
        if (status != DeliveryStatus.Sent)
            logger.LogWarning("Delivery {DeliveryId} attempt {Attempt}: {Error}", delivery.Id, delivery.Attempts, result.Error);

        var backoff = Backoff.Exponential(delivery.Attempts, TimeSpan.FromSeconds(30), TimeSpan.FromHours(1));
        var nextAttemptAt = clock.GetUtcNow() + (result.RetryAfter > backoff ? result.RetryAfter.Value : backoff);

        // The attempt number acts as a fencing token: a worker that outlived its lease cannot overwrite its successor.
        // Runs despite cancellation, as the message has already left.
        await db.PushDeliveries
            .Where(d => d.Id == delivery.Id && d.Status == DeliveryStatus.Sending && d.Attempts == delivery.Attempts)
            .ExecuteUpdateAsync(s => s
                .SetProperty(d => d.Status, status)
                .SetProperty(d => d.NextAttemptAt, nextAttemptAt)
                .SetProperty(d => d.LastError, result.Error), CancellationToken.None);
    }
}

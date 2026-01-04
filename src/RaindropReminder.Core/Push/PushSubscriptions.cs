using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using RaindropReminder.Core.Data;
using RaindropReminder.Core.Domain;

namespace RaindropReminder.Core.Push;

/// <summary>Stores the devices that receive a user's reminders.</summary>
public class PushSubscriptions(AppDbContext db, SecretProtector protector, TimeProvider clock)
{
    public const int MaxPerUser = 10;

    /// <summary>Registers a device. Repeating the call refreshes its keys; the oldest device makes room when needed.</summary>
    public async Task SaveAsync(Guid userId, PushTarget target, CancellationToken ct)
    {
        var hash = PushTarget.Hash(target.Endpoint);
        var payload = protector.PushSubscriptions.Protect(JsonSerializer.Serialize(target));
        var now = clock.GetUtcNow();

        await using var tx = await db.Database.BeginTransactionAsync(ct);

        // An endpoint stands for a browser. Whoever signed in there last owns it, and the previous owner's queued
        // deliveries disappear with the old row instead of reaching the wrong person.
        await db.PushSubscriptions.Where(s => s.EndpointHash == hash && s.UserId != userId).ExecuteDeleteAsync(ct);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO push_subscriptions (id, user_id, endpoint_hash, protected_payload, created_at)
            VALUES ({Guid.CreateVersion7()}, {userId}, {hash}, {payload}, {now})
            ON CONFLICT (endpoint_hash) DO UPDATE SET protected_payload = EXCLUDED.protected_payload
            WHERE push_subscriptions.user_id = EXCLUDED.user_id
            """, ct);

        var surplus = await db.PushSubscriptions.Where(s => s.UserId == userId)
            .OrderByDescending(s => s.CreatedAt).ThenByDescending(s => s.Id).Skip(MaxPerUser).Select(s => s.Id).ToListAsync(ct);
        if (surplus.Count > 0)
            await db.PushSubscriptions.Where(s => surplus.Contains(s.Id)).ExecuteDeleteAsync(ct);

        await tx.CommitAsync(ct);
    }

    public Task DeleteAsync(Guid userId, string endpoint, CancellationToken ct)
    {
        var hash = PushTarget.Hash(endpoint);
        return db.PushSubscriptions.Where(s => s.UserId == userId && s.EndpointHash == hash).ExecuteDeleteAsync(ct);
    }

    public Task DeleteAsync(Guid subscriptionId, CancellationToken ct) =>
        db.PushSubscriptions.Where(s => s.Id == subscriptionId).ExecuteDeleteAsync(ct);

    /// <summary>Null when the key ring that encrypted the subscription is gone.</summary>
    public PushTarget? Read(PushSubscription subscription)
    {
        try
        {
            return JsonSerializer.Deserialize<PushTarget>(protector.PushSubscriptions.Unprotect(subscription.ProtectedPayload));
        }
        catch (CryptographicException)
        {
            return null;
        }
    }
}

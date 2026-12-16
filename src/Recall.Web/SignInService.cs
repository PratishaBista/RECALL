using Microsoft.EntityFrameworkCore;
using Recall.Core.Data;
using Recall.Core.Domain;
using Recall.Core.Services;
using Recall.Core.Reminders;

namespace Recall.Web;

/// <summary>
/// Completes the OAuth flow. An account at a service doubles as proof of identity, so there is no separate sign-up:
/// whoever controls a connected account is its user.
/// </summary>
public class SignInService(AppDbContext db, ConnectionTokens connectionTokens, TimeProvider clock)
{
    public async Task<Guid> CompleteAsync(IOAuthProvider provider, string code, string? timeZone, CancellationToken ct)
    {
        var account = await provider.CompleteAsync(code, ct);
        var now = clock.GetUtcNow();

        await using var tx = await db.Database.BeginTransactionAsync(ct);

        // Serialises simultaneous first sign-ins of the same account.
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({provider.Service + ":" + account.Id}, 0))", ct);

        var connection = await db.Connections.Include(c => c.Sync)
            .SingleOrDefaultAsync(c => c.Service == provider.Service && c.ExternalAccountId == account.Id, ct);
        User user;
        if (connection is null)
        {
            var settings = new ReminderSettings();
            if (timeZone is not null && SlotCalculator.IsValidTimeZone(timeZone)) settings.TimeZone = timeZone;
            var schedule = new Schedule();
            schedule.NextSlotAt = SlotCalculator.Next(now, settings.TimeZone, schedule.Times, schedule.Days);

            connection = new Connection
            {
                Service = provider.Service,
                ExternalAccountId = account.Id,
                CreatedAt = now,
                Sync = new SyncState(),
                Settings = new ConnectionSettings(),
            };
            user = new User { CreatedAt = now, Settings = settings, Schedules = [schedule], Connections = [connection] };
            db.Users.Add(user);
        }
        else
        {
            user = await db.Users.SingleAsync(u => u.Id == connection.UserId, ct);
        }

        var name = account.DisplayName;
        user.DisplayName = name.Length <= 200 ? name : name[..200];
        connectionTokens.Store(connection, account.Tokens);
        connection.Sync.NextSyncAt = now;

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return user.Id;
    }
}

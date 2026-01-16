using Microsoft.EntityFrameworkCore;
using RaindropReminder.Core.Data;
using RaindropReminder.Core.Domain;
using RaindropReminder.Core.Raindrop;
using RaindropReminder.Core.Reminders;

namespace RaindropReminder.Web;

/// <summary>Completes the OAuth flow. The Raindrop account doubles as the identity, so there is no separate sign-up.</summary>
public class SignInService(
    AppDbContext db, RaindropOAuthClient oauth, RaindropClient raindrop, RaindropTokenService tokenService, TimeProvider clock)
{
    public async Task<Guid> CompleteAsync(string code, string? timeZone, CancellationToken ct)
    {
        var tokens = await oauth.ExchangeCodeAsync(code, ct);
        var profile = await raindrop.GetUserAsync(tokens.AccessToken!, ct);
        var now = clock.GetUtcNow();

        await using var tx = await db.Database.BeginTransactionAsync(ct);

        // Serialises simultaneous first sign-ins of the same account.
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({profile.Id})", ct);

        var user = await db.Users.Include(u => u.Connection).Include(u => u.Sync)
            .SingleOrDefaultAsync(u => u.RaindropUserId == profile.Id, ct);
        if (user is null)
        {
            var settings = new ReminderSettings();
            if (timeZone is not null && SlotCalculator.IsValidTimeZone(timeZone)) settings.TimeZone = timeZone;
            settings.NextSlotAt = SlotCalculator.Next(now, settings.TimeZone, settings.NotificationTimes);

            user = new User
            {
                RaindropUserId = profile.Id,
                CreatedAt = now,
                Connection = new RaindropConnection(),
                Sync = new SyncState(),
                Settings = settings,
            };
            db.Users.Add(user);
        }

        var name = profile.FullName ?? "";
        user.DisplayName = name.Length <= 200 ? name : name[..200];
        tokenService.Store(user.Connection, tokens);
        user.Sync.NextSyncAt = now;

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return user.Id;
    }
}

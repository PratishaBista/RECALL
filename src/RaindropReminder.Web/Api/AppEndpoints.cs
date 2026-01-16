using Microsoft.EntityFrameworkCore;
using RaindropReminder.Core.Data;
using RaindropReminder.Core.Domain;
using RaindropReminder.Core.Push;
using RaindropReminder.Core.Reminders;

namespace RaindropReminder.Web.Api;

public record BookmarkDto(Guid Id, string Title, string Link, string Domain, bool Revisited, DateTimeOffset At);

public record SyncDto(
    bool NeedsReconnect, bool Scanning, DateTimeOffset? LastSuccessAt, string? Error, int Bookmarks, int Revisited, int Expected);

public record OverviewDto(
    string Name, SyncDto Sync, SettingsInput Settings, DateTimeOffset? NextReminderAt, int Devices, string VapidPublicKey,
    int Due, IReadOnlyList<BookmarkDto> Recent, IReadOnlyList<BookmarkDto> Upcoming);

public record PostponeRequest(int Days);

public static class AppEndpoints
{
    private const int ListLength = 6;

    public static void MapAppEndpoints(this RouteGroupBuilder api)
    {
        var secured = api.MapGroup("").RequireAuthorization();
        secured.MapGet("/overview", GetOverviewAsync);

        secured.MapPut("/settings", async (SettingsInput input, SettingsService settings, HttpContext http, CancellationToken ct) =>
        {
            var errors = input.Validate();
            if (errors.Count > 0) return Results.ValidationProblem(errors);
            await settings.UpdateAsync(http.User.UserId(), input, ct);
            return Results.NoContent();
        });

        secured.MapPost("/bookmarks/{id:guid}/revisited", async (Guid id, BookmarkActions actions, HttpContext http, CancellationToken ct) =>
            await actions.MarkRevisitedAsync(http.User.UserId(), id, ct) ? Results.NoContent() : Results.NotFound());

        secured.MapPost("/bookmarks/{id:guid}/postpone", async (
            Guid id, PostponeRequest request, BookmarkActions actions, HttpContext http, CancellationToken ct) =>
        {
            if (request.Days is < 1 or > ReminderSettings.MaxIntervalDays)
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["days"] = [$"Must be between 1 and {ReminderSettings.MaxIntervalDays}."] });
            return await actions.PostponeAsync(http.User.UserId(), id, request.Days, ct) ? Results.NoContent() : Results.NotFound();
        });
    }

    /// <summary>Everything the single screen shows, in one request.</summary>
    private static async Task<OverviewDto> GetOverviewAsync(
        HttpContext http, AppDbContext db, UpcomingReminders upcoming, VapidSigner vapid, TimeProvider clock, CancellationToken ct)
    {
        var userId = http.User.UserId();
        var user = await db.Users.AsNoTracking()
            .Include(u => u.Connection).Include(u => u.Sync).Include(u => u.Settings)
            .SingleAsync(u => u.Id == userId, ct);
        var (sync, settings, revisitedId) = (user.Sync, user.Settings, user.Connection.RevisitedCollectionId);

        var counts = await db.Bookmarks.Where(b => b.UserId == userId && b.RemovedAt == null)
            .GroupBy(b => b.MoveRequestedAt != null || b.CollectionId == revisitedId)
            .Select(g => new { Revisited = g.Key, Count = g.Count() }).ToListAsync(ct);

        var since = clock.GetUtcNow().AddDays(-14);
        var recent = await db.Reminders.AsNoTracking().Include(r => r.Bookmark)
            .Where(r => r.UserId == userId && r.Outcome == ReminderOutcome.Pending && r.SlotAt > since && r.Bookmark.RemovedAt == null)
            .OrderByDescending(r => r.SlotAt).Take(ListLength * 2).ToListAsync(ct);

        return new(
            user.DisplayName,
            new(
                NeedsReconnect: user.Connection.Status == ConnectionStatus.NeedsReconnect,
                Scanning: sync.LastFullSyncAt is null,
                sync.LastSuccessAt, sync.LastError,
                Bookmarks: counts.Sum(c => c.Count),
                Revisited: counts.Where(c => c.Revisited).Sum(c => c.Count),
                Expected: sync.RemoteCount),
            new(settings.Enabled, settings.TimeZone, settings.NotificationTimes, settings.IntervalDays,
                settings.RemindRevisited, settings.RevisitedIntervalDays, settings.BookmarksPerReminder),
            settings.NextSlotAt,
            Devices: await db.PushSubscriptions.CountAsync(s => s.UserId == userId, ct),
            vapid.PublicKey,
            Due: await upcoming.CountDueAsync(settings, revisitedId, ct),
            Recent: [.. recent.DistinctBy(r => r.BookmarkId).Take(ListLength).Select(r => ToDto(r.Bookmark, r.SlotAt, revisitedId))],
            Upcoming: [.. (await upcoming.GetAsync(settings, revisitedId, ListLength, ct)).Select(u => ToDto(u.Bookmark, u.At, revisitedId))]);
    }

    private static BookmarkDto ToDto(Bookmark b, DateTimeOffset at, long? revisitedId) =>
        new(b.Id, b.Title, b.Link, b.Domain, b.IsRevisited(revisitedId), at);
}

using Microsoft.EntityFrameworkCore;
using Recall.Core.Data;
using Recall.Core.Domain;
using Recall.Core.Push;
using Recall.Core.Reminders;

namespace Recall.Web.Api;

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
    private const int MutedListLength = 200;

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

        secured.MapGet("/services/{id:guid}/collections", async (Guid id, CollectionChoices choices, HttpContext http, CancellationToken ct) =>
            await choices.GetAsync(http.User.UserId(), id, ct) is { } list ? Results.Ok(list) : Results.NotFound());
        secured.MapPut("/services/{id:guid}/collections", async (
            Guid id, CollectionChoicesInput input, CollectionChoices choices, HttpContext http, CancellationToken ct) =>
            input.Included is null
                ? Results.ValidationProblem(new Dictionary<string, string[]> { ["included"] = ["Required."] })
                : Found(await choices.UpdateAsync(http.User.UserId(), id, input, ct)));

        MapItemActions(secured.MapGroup("/items/{id:guid}"));
        MapItemActions(secured.MapGroup("/bookmarks/{id:guid}")); // the old address, still used by notifications already on screen

        secured.MapGet("/items/muted", async (AppDbContext db, HttpContext http, CancellationToken ct) =>
        {
            var userId = http.User.UserId();
            var items = await db.Items.AsNoTracking()
                .Where(i => i.UserId == userId && i.MutedAt != null && i.RemovedAt == null)
                .OrderByDescending(i => i.MutedAt).Take(MutedListLength).ToListAsync(ct);
            return items.Select(i => ToDto(i, i.MutedAt!.Value));
        });
    }

    private static void MapItemActions(RouteGroupBuilder item)
    {
        item.MapPost("/revisited", async (Guid id, ItemActions actions, HttpContext http, CancellationToken ct) =>
            Found(await actions.MarkRevisitedAsync(http.User.UserId(), id, ct)));
        item.MapPost("/mute", async (Guid id, ItemActions actions, HttpContext http, CancellationToken ct) =>
            Found(await actions.MuteAsync(http.User.UserId(), id, ct)));
        item.MapPost("/unmute", async (Guid id, ItemActions actions, HttpContext http, CancellationToken ct) =>
            Found(await actions.UnmuteAsync(http.User.UserId(), id, ct)));
        item.MapPost("/postpone", async (
            Guid id, PostponeRequest request, ItemActions actions, HttpContext http, CancellationToken ct) =>
        {
            if (request.Days is < 1 or > ReminderSettings.MaxIntervalDays)
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["days"] = [$"Must be between 1 and {ReminderSettings.MaxIntervalDays}."] });
            return Found(await actions.PostponeAsync(http.User.UserId(), id, request.Days, ct));
        });
    }

    private static IResult Found(bool found) => found ? Results.NoContent() : Results.NotFound();

    /// <summary>Everything the single screen shows, in one request.</summary>
    private static async Task<OverviewDto> GetOverviewAsync(
        HttpContext http, AppDbContext db, UpcomingReminders upcoming, VapidSigner vapid, TimeProvider clock, CancellationToken ct)
    {
        var userId = http.User.UserId();
        var user = await db.Users.AsNoTracking()
            .Include(u => u.Settings).Include(u => u.Connections).ThenInclude(c => c.Sync)
            .SingleAsync(u => u.Id == userId, ct);

        // The screen shows a single service until there is a second one.
        var connection = user.Connections.OrderBy(c => c.CreatedAt).First();
        var (sync, settings) = (connection.Sync, user.Settings);

        var counts = await db.Items.Where(i => i.ConnectionId == connection.Id && i.RemovedAt == null)
            .GroupBy(i => i.IsRevisited)
            .Select(g => new { Revisited = g.Key, Count = g.Count() }).ToListAsync(ct);

        var since = clock.GetUtcNow().AddDays(-14);
        var recent = await db.Reminders.AsNoTracking().Include(r => r.Item)
            .Where(r => r.UserId == userId && r.Outcome == ReminderOutcome.Pending && r.SlotAt > since && r.Item.RemovedAt == null)
            .OrderByDescending(r => r.SlotAt).Take(ListLength * 2).ToListAsync(ct);

        return new(
            user.DisplayName,
            new(
                NeedsReconnect: connection.Status == ConnectionStatus.NeedsReconnect,
                Scanning: sync.LastSuccessAt is null,
                sync.LastSuccessAt, sync.LastError,
                Bookmarks: counts.Sum(c => c.Count),
                Revisited: counts.Where(c => c.Revisited).Sum(c => c.Count),
                Expected: sync.ExpectedItems),
            new(settings.Enabled, settings.TimeZone, settings.NotificationTimes, settings.IntervalDays,
                settings.RemindRevisited, settings.RevisitedIntervalDays, settings.BookmarksPerReminder),
            settings.NextSlotAt,
            Devices: await db.PushSubscriptions.CountAsync(s => s.UserId == userId, ct),
            vapid.PublicKey,
            Due: await upcoming.CountDueAsync(settings, ct),
            Recent: [.. recent.DistinctBy(r => r.ItemId).Take(ListLength).Select(r => ToDto(r.Item, r.SlotAt))],
            Upcoming: [.. (await upcoming.GetAsync(settings, ListLength, ct)).Select(u => ToDto(u.Item, u.At))]);
    }

    private static BookmarkDto ToDto(Item i, DateTimeOffset at) =>
        new(i.Id, i.Title, i.Link, i.Domain, i.IsRevisited, at);
}

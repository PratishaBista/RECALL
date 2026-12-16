using Microsoft.EntityFrameworkCore;
using Recall.Core.Data;
using Recall.Core.Domain;
using Recall.Core.Push;
using Recall.Core.Reminders;

namespace Recall.Web.Api;

public record ItemDto(Guid Id, string Service, string Title, string Link, string Domain, bool Revisited, DateTimeOffset At);

/// <param name="InRotation">Items that can come up: not muted, excluded, paused or switched off.</param>
public record ServiceDto(
    Guid Id, string Service, bool NeedsReconnect, DateTimeOffset? LastSuccessAt, string? Error,
    int Items, int Expected, int Revisited, int Muted, int InRotation, ServiceSettingsInput Settings);

public record OverviewDto(
    string Name, SettingsInput Settings, IReadOnlyList<ServiceDto> Services, int Devices, string VapidPublicKey, int Due,
    IReadOnlyList<ItemDto> Recent, IReadOnlyList<ItemDto> Upcoming);

public record PostponeRequest(int Days);

public static class AppEndpoints
{
    private const int RecentLength = 8;
    private const int UpcomingLength = 20;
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

        secured.MapPut("/services/{id:guid}/settings", async (
            Guid id, ServiceSettingsInput input, SettingsService settings, HttpContext http, CancellationToken ct) =>
        {
            var errors = input.Validate();
            return errors.Count > 0 ? Results.ValidationProblem(errors) : Found(await settings.UpdateServiceAsync(http.User.UserId(), id, input, ct));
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
            var services = await db.Connections.Where(c => c.UserId == userId).ToDictionaryAsync(c => c.Id, c => c.Service, ct);
            return items.Select(i => ToDto(i, i.MutedAt!.Value, services));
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
            if (request.Days is < 1 or > ConnectionSettings.MaxIntervalDays)
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["days"] = [$"Must be between 1 and {ConnectionSettings.MaxIntervalDays}."] });
            return Found(await actions.PostponeAsync(http.User.UserId(), id, request.Days, ct));
        });
    }

    private static IResult Found(bool found) => found ? Results.NoContent() : Results.NotFound();

    /// <summary>Everything the app shows apart from lists opened on demand, in one request.</summary>
    private static async Task<OverviewDto> GetOverviewAsync(
        HttpContext http, AppDbContext db, ReminderQueue queue, UpcomingReminders upcoming, VapidSigner vapid, TimeProvider clock, CancellationToken ct)
    {
        var userId = http.User.UserId();
        var now = clock.GetUtcNow();
        var user = await db.Users.AsNoTracking().AsSplitQuery()
            .Include(u => u.Settings).Include(u => u.Schedules)
            .Include(u => u.Connections).ThenInclude(c => c.Sync)
            .Include(u => u.Connections).ThenInclude(c => c.Settings)
            .SingleAsync(u => u.Id == userId, ct);
        var services = user.Connections.ToDictionary(c => c.Id, c => c.Service);

        var counts = await db.Items.Where(i => i.UserId == userId && i.RemovedAt == null).GroupBy(i => i.ConnectionId)
            .Select(g => new { g.Key, All = g.Count(), Revisited = g.Count(i => i.IsRevisited), Muted = g.Count(i => i.MutedAt != null) })
            .ToDictionaryAsync(g => g.Key, ct);
        var inRotation = await queue.Eligible(userId).GroupBy(i => i.ConnectionId)
            .Select(g => new { g.Key, All = g.Count(), Due = g.Count(i => i.NextDueAt <= now) }).ToDictionaryAsync(g => g.Key, ct);

        var since = now.AddDays(-14);
        var recent = await db.Reminders.AsNoTracking().Include(r => r.Item)
            .Where(r => r.UserId == userId && r.Outcome == ReminderOutcome.Pending && r.SlotAt > since && r.Item.RemovedAt == null)
            .OrderByDescending(r => r.SlotAt).Take(RecentLength * 2).ToListAsync(ct);

        return new(
            user.DisplayName,
            new(user.Settings.Enabled, user.Settings.TimeZone, SchedulesOf(user, null)),
            [.. user.Connections.OrderBy(c => c.CreatedAt).Select(c =>
            {
                var count = counts.GetValueOrDefault(c.Id);
                return new ServiceDto(
                    c.Id, c.Service, c.Status == ConnectionStatus.NeedsReconnect, c.Sync.LastSuccessAt, c.Sync.LastError,
                    Items: count?.All ?? 0, Expected: c.Sync.ExpectedItems, Revisited: count?.Revisited ?? 0, Muted: count?.Muted ?? 0,
                    InRotation: inRotation.GetValueOrDefault(c.Id)?.All ?? 0,
                    new(c.Settings.Paused, c.Settings.IntervalDays, c.Settings.RemindRevisited, c.Settings.RevisitedIntervalDays, SchedulesOf(user, c.Id)));
            })],
            Devices: await db.PushSubscriptions.CountAsync(s => s.UserId == userId, ct),
            vapid.PublicKey,
            Due: inRotation.Values.Sum(r => r.Due),
            Recent: [.. recent.DistinctBy(r => r.ItemId).Take(RecentLength).Select(r => ToDto(r.Item, r.SlotAt, services))],
            Upcoming: [.. (await upcoming.GetAsync(userId, UpcomingLength, ct)).Select(u => ToDto(u.Item, u.At, services))]);
    }

    private static List<ScheduleInput> SchedulesOf(User user, Guid? connectionId) =>
        [.. user.Schedules.Where(s => s.ConnectionId == connectionId).OrderBy(s => s.Position)
            .Select(s => new ScheduleInput(s.Days, s.Times, s.ItemsPerReminder))];

    private static ItemDto ToDto(Item i, DateTimeOffset at, Dictionary<Guid, string> services) =>
        new(i.Id, services[i.ConnectionId], i.Title, i.Link, i.Domain, i.IsRevisited, at);
}

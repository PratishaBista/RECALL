using Microsoft.EntityFrameworkCore;
using RaindropReminder.Core.Data;
using RaindropReminder.Core.Push;

namespace RaindropReminder.Web.Api;

public static class PushEndpoints
{
    private record UnsubscribeRequest(string Endpoint);

    public static void MapPushEndpoints(this RouteGroupBuilder api)
    {
        var push = api.MapGroup("/push-subscriptions").RequireAuthorization();

        push.MapPut("", async (PushTarget target, PushSubscriptions subscriptions, HttpContext http, CancellationToken ct) =>
        {
            if (!target.IsValid())
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["endpoint"] = ["Unsupported push subscription."] });
            await subscriptions.SaveAsync(http.User.UserId(), target, ct);
            return Results.NoContent();
        });

        push.MapPost("/remove", async (UnsubscribeRequest request, PushSubscriptions subscriptions, HttpContext http, CancellationToken ct) =>
        {
            await subscriptions.DeleteAsync(http.User.UserId(), request.Endpoint, ct);
            return Results.NoContent();
        });

        push.MapPost("/test", SendTestAsync);
    }

    /// <summary>Lets users check their notification setup now instead of wondering tomorrow why nothing came.</summary>
    private static async Task<IResult> SendTestAsync(
        HttpContext http, AppDbContext db, PushSubscriptions subscriptions, IPushSender sender, CancellationToken ct)
    {
        var userId = http.User.UserId();
        var payload = new PushPayload("test", "Notifications are working", "This is where your bookmarks will show up.").ToBytes();
        var sent = 0;
        foreach (var subscription in await db.PushSubscriptions.AsNoTracking().Where(s => s.UserId == userId).ToListAsync(ct))
        {
            var target = subscriptions.Read(subscription);
            var result = target is null
                ? new PushResult(PushOutcome.Gone)
                : await sender.SendAsync(target, payload, TimeSpan.FromMinutes(5), "test", ct);
            if (result.Outcome == PushOutcome.Gone) await subscriptions.DeleteAsync(subscription.Id, ct);
            if (result.Outcome == PushOutcome.Accepted) sent++;
        }

        return sent > 0 ? Results.NoContent() : Results.Problem("No device could be reached.", statusCode: StatusCodes.Status502BadGateway);
    }
}

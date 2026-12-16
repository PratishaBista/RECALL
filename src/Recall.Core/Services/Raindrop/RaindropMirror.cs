using System.Net;
using Microsoft.EntityFrameworkCore;
using Recall.Core.Data;
using Recall.Core.Domain;

namespace Recall.Core.Services.Raindrop;

/// <summary>Moves revisited bookmarks into the Revisited collection.</summary>
public class RaindropMirror(AppDbContext db, RaindropClient raindrop, ConnectionTokens tokens) : IRevisitedMirror
{
    public string Service => RaindropOAuth.ServiceName;

    public async Task<MirrorOutcome> MarkRevisitedAsync(Connection connection, string externalId, CancellationToken ct)
    {
        var states = db.Set<RaindropState>().Where(s => s.ConnectionId == connection.Id);
        if (await states.Select(s => s.RevisitedCollectionId).SingleOrDefaultAsync(ct) is not { } collectionId) return MirrorOutcome.NotReady;

        var raindropId = long.Parse(externalId);
        try
        {
            return await tokens.CallAsync(connection.Id, t => MoveAsync(t, raindropId, collectionId, ct), ct);
        }
        catch (Exception e) when (e is InvalidDataException
            or HttpRequestException { StatusCode: >= HttpStatusCode.BadRequest and < HttpStatusCode.InternalServerError })
        {
            // The user may have deleted the collection. Forgetting the marker makes the next sync look for it, and
            // recreate it if necessary.
            await states.ExecuteUpdateAsync(s => s.SetProperty(x => x.ChangeMarker, (string?)null), ct);
            throw new ServiceRefusedException("Raindrop refused to move the bookmark.", e);
        }
    }

    private async Task<MirrorOutcome> MoveAsync(string token, long raindropId, long collectionId, CancellationToken ct)
    {
        try
        {
            await raindrop.MoveAsync(token, raindropId, collectionId, ct);
            return MirrorOutcome.Done;
        }
        catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            // Could equally mean that the collection is gone, which is a reason to retry.
            if (await raindrop.ExistsAsync(token, raindropId, ct)) throw;
            return MirrorOutcome.Gone;
        }
    }
}

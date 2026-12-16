using Microsoft.EntityFrameworkCore;
using Recall.Core.Data;
using Recall.Core.Domain;

namespace Recall.Core.Reminders;

public record CollectionDto(string Ref, string? ParentRef, string Title, bool Included, int Items);

public record CollectionList(bool IncludeNew, IReadOnlyList<CollectionDto> Collections);

/// <param name="Included">By reference. Collections that are not mentioned stay as they are.</param>
public record CollectionChoicesInput(bool IncludeNew, Dictionary<string, bool> Included);

/// <summary>Which collections of a service take part in reminders.</summary>
public class CollectionChoices(AppDbContext db)
{
    public async Task<CollectionList?> GetAsync(Guid userId, Guid connectionId, CancellationToken ct)
    {
        var settings = await SettingsOf(userId, connectionId).AsNoTracking().SingleOrDefaultAsync(ct);
        if (settings is null) return null;

        var counts = await db.Items
            .Where(i => i.ConnectionId == connectionId && i.RemovedAt == null && !i.IsRevisited && i.CollectionRef != null)
            .GroupBy(i => i.CollectionRef!).Select(g => new { g.Key, Count = g.Count() })
            .ToDictionaryAsync(g => g.Key, g => g.Count, ct);
        var collections = await db.Collections.AsNoTracking()
            .Where(c => c.ConnectionId == connectionId).OrderBy(c => c.Title).ThenBy(c => c.Ref).ToListAsync(ct);
        return new(settings.IncludeNewCollections,
            [.. collections.Select(c => new CollectionDto(c.Ref, c.ParentRef, c.Title, !c.Excluded, counts.GetValueOrDefault(c.Ref)))]);
    }

    public async Task<bool> UpdateAsync(Guid userId, Guid connectionId, CollectionChoicesInput input, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Settings.FromSql($"SELECT * FROM reminder_settings WHERE user_id = {userId} FOR UPDATE").AsNoTracking().SingleAsync(ct);
        var settings = await SettingsOf(userId, connectionId).SingleOrDefaultAsync(ct);
        if (settings is null) return false;

        settings.IncludeNewCollections = input.IncludeNew;
        foreach (var collection in await db.Collections.Where(c => c.ConnectionId == connectionId).ToListAsync(ct))
        {
            if (input.Included.TryGetValue(collection.Ref, out var included)) collection.Excluded = !included;
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }

    private IQueryable<ConnectionSettings> SettingsOf(Guid userId, Guid connectionId) =>
        db.ConnectionSettings.Where(s => s.ConnectionId == connectionId
            && db.Connections.Any(c => c.Id == connectionId && c.UserId == userId));
}

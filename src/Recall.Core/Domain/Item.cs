namespace Recall.Core.Domain;

public enum ItemKind
{
    Bookmark,
}

/// <summary>Something the user saved at a service and may want to come back to.</summary>
public class Item
{
    public Guid Id { get; init; } = Guid.CreateVersion7();

    /// <summary>Repeats the connection's user, because the reminder queue is read per user. The database keeps the two in step.</summary>
    public Guid UserId { get; init; }
    public Guid ConnectionId { get; init; }
    public string ExternalId { get; init; } = "";
    public ItemKind Kind { get; init; }

    public string Title { get; set; } = "";
    public string Link { get; set; } = "";
    public string Domain { get; set; } = "";

    /// <summary>The service's own grouping, such as a collection.</summary>
    public string? CollectionRef { get; set; }
    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>Last full scan that saw this item. Those a completed scan did not see are hidden.</summary>
    public Guid? LastSeenScanId { get; set; }

    /// <summary>
    /// Soft delete. Offset pagination can skip a row when the library changes mid-scan, so a missing item is hidden
    /// rather than erased: if it turns up again its reminder history is intact.
    /// </summary>
    public DateTimeOffset? RemovedAt { get; set; }

    public bool IsRevisited { get; set; }

    /// <summary>Set when the user never wants to be reminded of this again. Synchronisation leaves it alone.</summary>
    public DateTimeOffset? MutedAt { get; set; }

    /// <summary>Start of the current interval: when it was saved, last reminded about, or marked revisited.</summary>
    public DateTimeOffset CycleStartedAt { get; private set; }
    public DateTimeOffset? PostponedUntil { get; private set; }
    public DateTimeOffset NextDueAt { get; private set; }

    /// <summary>
    /// Outbox marker: the user marked this revisited and the service has not been told yet. While set, the local state
    /// wins over whatever synchronisation reads back.
    /// </summary>
    public DateTimeOffset? MirrorRequestedAt { get; private set; }
    public DateTimeOffset? MirrorNextAttemptAt { get; set; }
    public int MirrorAttempts { get; set; }

    public void StartCycle(DateTimeOffset from, int intervalDays)
    {
        CycleStartedAt = from;
        PostponedUntil = null;
        NextDueAt = from.AddDays(intervalDays);
    }

    /// <summary>Re-applies the interval without restarting the cycle. An explicit postponement is respected.</summary>
    public void ApplyInterval(int intervalDays) =>
        NextDueAt = PostponedUntil ?? CycleStartedAt.AddDays(intervalDays);

    public void Postpone(DateTimeOffset until)
    {
        PostponedUntil = until;
        NextDueAt = until;
    }

    public void RequestMirror(DateTimeOffset now)
    {
        MirrorRequestedAt = now;
        MirrorNextAttemptAt = now;
        MirrorAttempts = 0;
    }

    public void ClearMirror()
    {
        MirrorRequestedAt = null;
        MirrorNextAttemptAt = null;
        MirrorAttempts = 0;
    }
}

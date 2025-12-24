namespace RaindropReminder.Core.Domain;

public class Bookmark
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public Guid UserId { get; init; }
    public long RaindropId { get; init; }

    public string Title { get; set; } = "";
    public string Link { get; set; } = "";
    public string Domain { get; set; } = "";
    public long CollectionId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Last scan that saw this bookmark; see <see cref="SyncState.ScanId"/>.</summary>
    public Guid? LastSeenScanId { get; set; }

    /// <summary>
    /// Soft delete. Offset pagination can skip a row when the library changes mid-scan, so a missing bookmark is hidden
    /// rather than erased: if it turns up again its reminder history is intact.
    /// </summary>
    public DateTimeOffset? RemovedAt { get; set; }

    /// <summary>Start of the current interval: when it was saved, last reminded about, or marked revisited.</summary>
    public DateTimeOffset CycleStartedAt { get; private set; }
    public DateTimeOffset? PostponedUntil { get; private set; }
    public DateTimeOffset NextDueAt { get; private set; }

    /// <summary>
    /// Outbox marker: the user marked this revisited and Raindrop has not been updated yet. While set, the local state
    /// wins over whatever synchronisation reads back.
    /// </summary>
    public DateTimeOffset? MoveRequestedAt { get; private set; }
    public DateTimeOffset? MoveNextAttemptAt { get; set; }
    public int MoveAttempts { get; set; }

    public bool IsRevisited(long? revisitedCollectionId) =>
        MoveRequestedAt is not null || (revisitedCollectionId is not null && CollectionId == revisitedCollectionId);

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

    public void RequestMoveToRevisited(DateTimeOffset now)
    {
        MoveRequestedAt = now;
        MoveNextAttemptAt = now;
        MoveAttempts = 0;
    }

    public void CompleteMove(long revisitedCollectionId)
    {
        CollectionId = revisitedCollectionId;
        ClearMove();
    }

    public void ClearMove()
    {
        MoveRequestedAt = null;
        MoveNextAttemptAt = null;
        MoveAttempts = 0;
    }
}

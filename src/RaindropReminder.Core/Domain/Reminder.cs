namespace RaindropReminder.Core.Domain;

public enum ReminderOutcome
{
    Pending,
    Revisited,
    Postponed,
}

/// <summary>One bookmark surfaced in one notification slot.</summary>
public class Reminder
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public Guid UserId { get; init; }
    public Guid BookmarkId { get; init; }
    public DateTimeOffset SlotAt { get; init; }
    public ReminderOutcome Outcome { get; set; }

    public Bookmark Bookmark { get; init; } = null!;
    public List<PushDelivery> Deliveries { get; init; } = [];
}

public class PushSubscription
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public Guid UserId { get; init; }

    /// <summary>SHA-256 of the endpoint: lets the database enforce uniqueness without holding the endpoint in clear.</summary>
    public byte[] EndpointHash { get; init; } = [];

    /// <summary>Endpoint and keys, encrypted. Whoever holds them can push to the device.</summary>
    public string ProtectedPayload { get; set; } = "";
    public DateTimeOffset CreatedAt { get; init; }
}

public enum DeliveryStatus
{
    Pending,
    Sending,
    Sent,
    Failed,
    /// <summary>No longer relevant: the user acted on the bookmark first, or the reminder went stale.</summary>
    Cancelled,
}

/// <summary>Outbox row: one reminder going to one device.</summary>
public class PushDelivery
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public Guid ReminderId { get; init; }
    public Guid SubscriptionId { get; init; }

    public DeliveryStatus Status { get; set; }
    public int Attempts { get; set; }

    /// <summary>When pending, the earliest next attempt. When sending, the moment the lease lapses.</summary>
    public DateTimeOffset NextAttemptAt { get; set; }
    public DateTimeOffset ExpiresAt { get; init; }
    public string? LastError { get; set; }

    public Reminder Reminder { get; init; } = null!;
    public PushSubscription Subscription { get; init; } = null!;
}

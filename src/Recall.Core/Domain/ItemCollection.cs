namespace Recall.Core.Domain;

/// <summary>A group the user made at the service, such as a Raindrop collection. The choice is ours, the rest is a copy.</summary>
public class ItemCollection
{
    public const int MaxReference = 200;

    public Guid ConnectionId { get; init; }

    /// <summary>The service's id, matched by <see cref="Item.CollectionRef"/>.</summary>
    public string Ref { get; init; } = "";
    public string? ParentRef { get; set; }
    public string Title { get; set; } = "";

    /// <summary>The user does not want reminders about anything in here.</summary>
    public bool Excluded { get; set; }
}

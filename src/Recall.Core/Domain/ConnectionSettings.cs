namespace Recall.Core.Domain;

/// <summary>What the user wants to be reminded of from one service.</summary>
public class ConnectionSettings
{
    public Guid ConnectionId { get; init; }

    /// <summary>Whether collections that appear later take part, unless the one they are in says otherwise.</summary>
    public bool IncludeNewCollections { get; set; } = true;
}

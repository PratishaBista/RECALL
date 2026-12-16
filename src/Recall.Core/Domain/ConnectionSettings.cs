namespace Recall.Core.Domain;

/// <summary>What the user wants to be reminded of from one service.</summary>
public class ConnectionSettings
{
    public const int MaxIntervalDays = 365;

    public Guid ConnectionId { get; init; }
    public bool Paused { get; set; }

    /// <summary>Minimum number of days before the same item comes round again.</summary>
    public int IntervalDays { get; set; } = 7;
    public bool RemindRevisited { get; set; } = true;
    public int RevisitedIntervalDays { get; set; } = 30;

    /// <summary>Whether collections that appear later take part, unless the one they are in says otherwise.</summary>
    public bool IncludeNewCollections { get; set; } = true;

    /// <summary>The last slot that contained something from this service. Services sharing a schedule take turns by it.</summary>
    public DateTimeOffset? LastRemindedAt { get; set; }

    public int IntervalFor(bool revisited) => revisited ? RevisitedIntervalDays : IntervalDays;
}

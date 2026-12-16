namespace Recall.Core.Domain;

/// <summary>A Recall account. Who it belongs to is established through its connections.</summary>
public class User
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public string DisplayName { get; set; } = "";
    public DateTimeOffset CreatedAt { get; init; }

    public ReminderSettings Settings { get; init; } = null!;
    public List<Schedule> Schedules { get; init; } = [];
    public List<Connection> Connections { get; init; } = [];
}

namespace Recall.Core.Domain;

/// <summary>
/// What applies to all of a user's reminders. Its row doubles as the lock for everything that decides what comes up when:
/// shared by whoever reads the rules, exclusive for whoever changes them or sends reminders.
/// </summary>
public class ReminderSettings
{
    public Guid UserId { get; init; }
    public bool Enabled { get; set; } = true;

    /// <summary>IANA identifier, e.g. <c>Asia/Kathmandu</c>.</summary>
    public string TimeZone { get; set; } = "Etc/UTC";
}

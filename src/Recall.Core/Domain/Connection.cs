namespace Recall.Core.Domain;

public enum ConnectionStatus
{
    Active,
    /// <summary>The service rejected our credentials; the user has to connect again.</summary>
    NeedsReconnect,
}

/// <summary>A user's account at a service that Recall reads from.</summary>
public class Connection
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public Guid UserId { get; init; }

    /// <summary>Identifies the adapter, e.g. <c>raindrop</c>.</summary>
    public string Service { get; init; } = "";

    /// <summary>The user's id at the service.</summary>
    public string ExternalAccountId { get; init; } = "";
    public ConnectionStatus Status { get; set; }
    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>Encrypted with ASP.NET Data Protection, never stored or logged in plain text.</summary>
    public string ProtectedAccessToken { get; set; } = "";
    public string ProtectedRefreshToken { get; set; } = "";
    public DateTimeOffset AccessTokenExpiresAt { get; set; }

    public SyncState Sync { get; init; } = null!;
    public ConnectionSettings Settings { get; init; } = null!;
}

/// <summary>When a connection is synchronised next and how it went. Progress within a run belongs to the adapter.</summary>
public class SyncState
{
    public Guid ConnectionId { get; init; }

    public DateTimeOffset NextSyncAt { get; set; }
    public DateTimeOffset? LeaseUntil { get; set; }

    /// <summary>Start of the last run that completed. Null until the first one has.</summary>
    public DateTimeOffset? LastSuccessAt { get; set; }

    /// <summary>How many items the service says there are.</summary>
    public int ExpectedItems { get; set; }
    public int ConsecutiveFailures { get; set; }
    public string? LastError { get; set; }
}

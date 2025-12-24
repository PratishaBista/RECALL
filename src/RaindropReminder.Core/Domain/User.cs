namespace RaindropReminder.Core.Domain;

/// <summary>An account, identified by the Raindrop.io user it was created from.</summary>
public class User
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public long RaindropUserId { get; init; }
    public string DisplayName { get; set; } = "";
    public DateTimeOffset CreatedAt { get; init; }

    public RaindropConnection Connection { get; init; } = null!;
    public SyncState Sync { get; init; } = null!;
    public ReminderSettings Settings { get; init; } = null!;
}

public enum ConnectionStatus
{
    Active,
    /// <summary>Raindrop rejected our credentials; the user has to sign in again.</summary>
    NeedsReconnect,
}

public class RaindropConnection
{
    public Guid UserId { get; init; }
    public ConnectionStatus Status { get; set; }

    /// <summary>Encrypted with ASP.NET Data Protection, never stored or logged in plain text.</summary>
    public string ProtectedAccessToken { get; set; } = "";
    public string ProtectedRefreshToken { get; set; } = "";
    public DateTimeOffset AccessTokenExpiresAt { get; set; }

    public long? RevisitedCollectionId { get; set; }
}

/// <summary>Everything needed to resume synchronisation after a restart.</summary>
public class SyncState
{
    public Guid UserId { get; init; }

    public DateTimeOffset NextSyncAt { get; set; }
    public DateTimeOffset? LeaseUntil { get; set; }

    public DateTimeOffset? LastSuccessAt { get; set; }
    public DateTimeOffset? LastFullSyncAt { get; set; }

    /// <summary>Raindrop's <c>changedBookmarksDate</c> as of the last successful sync. Compared for equality only.</summary>
    public string? ChangeMarker { get; set; }

    /// <summary>Set while a full scan is in progress. Bookmarks not stamped with it are swept at the end.</summary>
    public Guid? ScanId { get; set; }
    public int ScanNextPage { get; set; }

    public int RemoteCount { get; set; }
    public int ConsecutiveFailures { get; set; }
    public string? LastError { get; set; }
}

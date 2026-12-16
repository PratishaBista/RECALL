using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Recall.Core.Domain;

namespace Recall.Core.Services.Raindrop;

/// <summary>What the Raindrop adapter has to remember about a connection, including how far a full scan has got.</summary>
public class RaindropState
{
    public Guid ConnectionId { get; init; }
    public long? RevisitedCollectionId { get; set; }

    /// <summary>Raindrop's <c>changedBookmarksDate</c> as of the last successful sync. Compared for equality only.</summary>
    public string? ChangeMarker { get; set; }
    public DateTimeOffset? LastFullSyncAt { get; set; }

    /// <summary>Set while a full scan is in progress.</summary>
    public Guid? ScanId { get; set; }
    public int ScanNextPage { get; set; }
}

public class RaindropStateConfiguration : IEntityTypeConfiguration<RaindropState>
{
    public void Configure(EntityTypeBuilder<RaindropState> e)
    {
        e.ToTable("raindrop_state");
        e.HasKey(x => x.ConnectionId);
        e.Property(x => x.ChangeMarker).HasMaxLength(64);
        e.HasOne<Connection>().WithOne().HasForeignKey<RaindropState>(x => x.ConnectionId).OnDelete(DeleteBehavior.Cascade);
    }
}

using Microsoft.EntityFrameworkCore;
using RaindropReminder.Core.Domain;

namespace RaindropReminder.Core.Data;

public class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<User> Users => Set<User>();
    public DbSet<RaindropConnection> Connections => Set<RaindropConnection>();
    public DbSet<SyncState> SyncStates => Set<SyncState>();
    public DbSet<ReminderSettings> Settings => Set<ReminderSettings>();
    public DbSet<Bookmark> Bookmarks => Set<Bookmark>();
    public DbSet<Reminder> Reminders => Set<Reminder>();
    public DbSet<PushSubscription> PushSubscriptions => Set<PushSubscription>();
    public DbSet<PushDelivery> PushDeliveries => Set<PushDelivery>();

    protected override void ConfigureConventions(ModelConfigurationBuilder builder)
    {
        builder.Properties<ConnectionStatus>().HaveConversion<string>().HaveMaxLength(20);
        builder.Properties<ReminderOutcome>().HaveConversion<string>().HaveMaxLength(20);
        builder.Properties<DeliveryStatus>().HaveConversion<string>().HaveMaxLength(20);
    }

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<User>(e =>
        {
            e.ToTable("users");
            e.HasIndex(x => x.RaindropUserId).IsUnique();
            e.Property(x => x.DisplayName).HasMaxLength(200);
            e.HasOne(x => x.Connection).WithOne().HasForeignKey<RaindropConnection>(x => x.UserId);
            e.HasOne(x => x.Sync).WithOne().HasForeignKey<SyncState>(x => x.UserId);
            e.HasOne(x => x.Settings).WithOne().HasForeignKey<ReminderSettings>(x => x.UserId);
        });

        model.Entity<RaindropConnection>(e =>
        {
            e.ToTable("raindrop_connections");
            e.HasKey(x => x.UserId);
        });

        model.Entity<SyncState>(e =>
        {
            e.ToTable("sync_states");
            e.HasKey(x => x.UserId);
            e.HasIndex(x => x.NextSyncAt);
            e.Property(x => x.ChangeMarker).HasMaxLength(64);
            e.Property(x => x.LastError).HasMaxLength(500);
        });

        model.Entity<ReminderSettings>(e =>
        {
            e.ToTable("reminder_settings", t =>
            {
                t.HasCheckConstraint("ck_settings_interval", $"interval_days BETWEEN 1 AND {ReminderSettings.MaxIntervalDays}");
                t.HasCheckConstraint("ck_settings_revisited_interval", $"revisited_interval_days BETWEEN 1 AND {ReminderSettings.MaxIntervalDays}");
                t.HasCheckConstraint("ck_settings_batch", $"bookmarks_per_reminder BETWEEN 1 AND {ReminderSettings.MaxBookmarksPerReminder}");
                t.HasCheckConstraint("ck_settings_times", $"cardinality(notification_times) BETWEEN 1 AND {ReminderSettings.MaxTimesPerDay}");
                t.HasCheckConstraint("ck_settings_slot", "enabled = (next_slot_at IS NOT NULL)");
            });
            e.HasKey(x => x.UserId);
            e.Property(x => x.TimeZone).HasMaxLength(64);
            e.HasIndex(x => x.NextSlotAt);
        });

        model.Entity<Bookmark>(e =>
        {
            e.ToTable("bookmarks");
            e.HasOne<User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.UserId, x.RaindropId }).IsUnique();

            // Matches the scheduler's ORDER BY exactly, so picking the next reminder is an index range read.
            e.HasIndex(x => new { x.UserId, x.PostponedUntil, x.NextDueAt })
                .HasFilter("removed_at IS NULL").HasDatabaseName("ix_bookmarks_queue");

            e.HasIndex(x => x.MoveNextAttemptAt)
                .HasFilter("move_requested_at IS NOT NULL").HasDatabaseName("ix_bookmarks_pending_move");
        });

        model.Entity<Reminder>(e =>
        {
            e.ToTable("reminders");
            e.HasOne<User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Bookmark).WithMany().HasForeignKey(x => x.BookmarkId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.UserId, x.SlotAt, x.BookmarkId }).IsUnique();
            e.HasIndex(x => x.SlotAt);
        });

        model.Entity<PushSubscription>(e =>
        {
            e.ToTable("push_subscriptions");
            e.HasOne<User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => x.EndpointHash).IsUnique();
        });

        model.Entity<PushDelivery>(e =>
        {
            e.ToTable("push_deliveries");
            e.HasOne(x => x.Reminder).WithMany(x => x.Deliveries).HasForeignKey(x => x.ReminderId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Subscription).WithMany().HasForeignKey(x => x.SubscriptionId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.ReminderId, x.SubscriptionId }).IsUnique();
            e.HasIndex(x => x.NextAttemptAt)
                .HasFilter("status IN ('Pending', 'Sending')").HasDatabaseName("ix_push_deliveries_outbox");
        });

        UseSnakeCaseColumns(model);
    }

    /// <summary>Conventional PostgreSQL names keep hand-written SQL free of quoted identifiers.</summary>
    private static void UseSnakeCaseColumns(ModelBuilder model)
    {
        foreach (var property in model.Model.GetEntityTypes().SelectMany(e => e.GetProperties()))
        {
            property.SetColumnName(string.Concat(property.Name.Select((c, i) =>
                char.IsUpper(c) && i > 0 ? "_" + char.ToLowerInvariant(c) : char.ToLowerInvariant(c).ToString())));
        }
    }
}

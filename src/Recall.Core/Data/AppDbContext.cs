using Microsoft.EntityFrameworkCore;
using Recall.Core.Domain;

namespace Recall.Core.Data;

public class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<User> Users => Set<User>();
    public DbSet<Connection> Connections => Set<Connection>();
    public DbSet<SyncState> SyncStates => Set<SyncState>();
    public DbSet<ReminderSettings> Settings => Set<ReminderSettings>();
    public DbSet<Schedule> Schedules => Set<Schedule>();
    public DbSet<ConnectionSettings> ConnectionSettings => Set<ConnectionSettings>();
    public DbSet<ItemCollection> Collections => Set<ItemCollection>();
    public DbSet<Item> Items => Set<Item>();
    public DbSet<Reminder> Reminders => Set<Reminder>();
    public DbSet<PushSubscription> PushSubscriptions => Set<PushSubscription>();
    public DbSet<PushDelivery> PushDeliveries => Set<PushDelivery>();

    protected override void ConfigureConventions(ModelConfigurationBuilder builder)
    {
        builder.Properties<ConnectionStatus>().HaveConversion<string>().HaveMaxLength(20);
        builder.Properties<ItemKind>().HaveConversion<string>().HaveMaxLength(20);
        builder.Properties<ReminderOutcome>().HaveConversion<string>().HaveMaxLength(20);
        builder.Properties<DeliveryStatus>().HaveConversion<string>().HaveMaxLength(20);
    }

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<User>(e =>
        {
            e.ToTable("users");
            e.Property(x => x.DisplayName).HasMaxLength(200);
            e.HasOne(x => x.Settings).WithOne().HasForeignKey<ReminderSettings>(x => x.UserId);
            e.HasMany(x => x.Schedules).WithOne().HasForeignKey(x => x.UserId);
            e.HasMany(x => x.Connections).WithOne().HasForeignKey(x => x.UserId);
        });

        model.Entity<Connection>(e =>
        {
            e.ToTable("connections");
            e.Property(x => x.Service).HasMaxLength(40);
            e.Property(x => x.ExternalAccountId).HasMaxLength(200);
            e.HasIndex(x => new { x.Service, x.ExternalAccountId }).IsUnique();
            e.HasIndex(x => new { x.UserId, x.Service }).IsUnique();
            e.HasAlternateKey(x => new { x.Id, x.UserId }); // target of the foreign keys that include the user
            e.HasOne(x => x.Sync).WithOne().HasForeignKey<SyncState>(x => x.ConnectionId);
            e.HasOne(x => x.Settings).WithOne().HasForeignKey<ConnectionSettings>(x => x.ConnectionId);
        });

        model.Entity<ConnectionSettings>(e =>
        {
            e.ToTable("connection_settings", t =>
            {
                t.HasCheckConstraint("ck_connection_settings_interval", $"interval_days BETWEEN 1 AND {Domain.ConnectionSettings.MaxIntervalDays}");
                t.HasCheckConstraint("ck_connection_settings_revisited_interval", $"revisited_interval_days BETWEEN 1 AND {Domain.ConnectionSettings.MaxIntervalDays}");
            });
            e.HasKey(x => x.ConnectionId);
        });

        model.Entity<ItemCollection>(e =>
        {
            e.ToTable("collections");
            e.HasKey(x => new { x.ConnectionId, x.Ref });
            e.Property(x => x.Ref).HasMaxLength(ItemCollection.MaxReference);
            e.Property(x => x.ParentRef).HasMaxLength(ItemCollection.MaxReference);
            e.HasOne<Connection>().WithMany().HasForeignKey(x => x.ConnectionId).OnDelete(DeleteBehavior.Cascade);
        });

        model.Entity<SyncState>(e =>
        {
            e.ToTable("sync_states");
            e.HasKey(x => x.ConnectionId);
            e.HasIndex(x => x.NextSyncAt);
            e.Property(x => x.LastError).HasMaxLength(500);
        });

        model.Entity<ReminderSettings>(e =>
        {
            e.ToTable("reminder_settings");
            e.HasKey(x => x.UserId);
            e.Property(x => x.TimeZone).HasMaxLength(64);
        });

        model.Entity<Schedule>(e =>
        {
            e.ToTable("schedules", t =>
            {
                t.HasCheckConstraint("ck_schedules_days", $"days BETWEEN 1 AND {(int)Weekdays.All}");
                t.HasCheckConstraint("ck_schedules_times", $"cardinality(times) BETWEEN 1 AND {Schedule.MaxTimes}");
                t.HasCheckConstraint("ck_schedules_items", $"items_per_reminder BETWEEN 1 AND {Schedule.MaxItems}");
            });

            // As for items: a schedule can only be for a connection of the same user.
            e.HasOne<Connection>().WithMany().HasForeignKey(x => new { x.ConnectionId, x.UserId })
                .HasPrincipalKey(x => new { x.Id, x.UserId }).IsRequired(false).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => x.NextSlotAt);
        });

        model.Entity<Item>(e =>
        {
            e.ToTable("items");
            e.Property(x => x.ExternalId).HasMaxLength(200);
            e.Property(x => x.CollectionRef).HasMaxLength(ItemCollection.MaxReference);

            // Includes the user, so an item can never belong to someone other than the owner of its connection.
            e.HasOne<Connection>().WithMany().HasForeignKey(x => new { x.ConnectionId, x.UserId })
                .HasPrincipalKey(x => new { x.Id, x.UserId }).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.ConnectionId, x.ExternalId }).IsUnique();

            // The order of ReminderQueue, so that whatever comes up next is read first.
            e.HasIndex(x => new { x.ConnectionId, x.PostponedUntil, x.NextDueAt })
                .HasFilter("removed_at IS NULL AND muted_at IS NULL").HasDatabaseName("ix_items_queue");

            e.HasIndex(x => x.MirrorNextAttemptAt)
                .HasFilter("mirror_requested_at IS NOT NULL").HasDatabaseName("ix_items_pending_mirror");
        });

        model.Entity<Reminder>(e =>
        {
            e.ToTable("reminders");
            e.HasOne<User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Item).WithMany().HasForeignKey(x => x.ItemId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.UserId, x.SlotAt, x.ItemId }).IsUnique();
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

        // Tables that belong to a single service are configured next to its adapter.
        model.ApplyConfigurationsFromAssembly(typeof(AppDbContext).Assembly);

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

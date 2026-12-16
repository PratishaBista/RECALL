using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Recall.Core.Data.Migrations
{
    /// <summary>
    /// Moves the times to schedules and the intervals to each service. Written by hand: the generated version would have
    /// dropped what users had chosen. MigrationTests compares the outcome with the model.
    /// </summary>
    public partial class Schedules : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                CREATE TABLE schedules (
                    id uuid NOT NULL,
                    user_id uuid NOT NULL,
                    connection_id uuid,
                    position integer NOT NULL,
                    days integer NOT NULL,
                    times time without time zone[] NOT NULL,
                    items_per_reminder integer NOT NULL,
                    next_slot_at timestamp with time zone,
                    CONSTRAINT "PK_schedules" PRIMARY KEY (id),
                    CONSTRAINT ck_schedules_days CHECK (days BETWEEN 1 AND 127),
                    CONSTRAINT ck_schedules_items CHECK (items_per_reminder BETWEEN 1 AND 5),
                    CONSTRAINT ck_schedules_times CHECK (cardinality(times) BETWEEN 1 AND 6),
                    CONSTRAINT "FK_schedules_connections_connection_id_user_id" FOREIGN KEY (connection_id, user_id) REFERENCES connections (id, user_id) ON DELETE CASCADE,
                    CONSTRAINT "FK_schedules_users_user_id" FOREIGN KEY (user_id) REFERENCES users (id) ON DELETE CASCADE
                );
                -- The next slot is taken over as it is, so nobody's next reminder moves.
                INSERT INTO schedules
                SELECT gen_random_uuid(), user_id, NULL, 0, 127, notification_times, bookmarks_per_reminder, next_slot_at
                FROM reminder_settings;
                CREATE INDEX "IX_schedules_connection_id_user_id" ON schedules (connection_id, user_id);
                CREATE INDEX "IX_schedules_next_slot_at" ON schedules (next_slot_at);
                CREATE INDEX "IX_schedules_user_id" ON schedules (user_id);

                ALTER TABLE connection_settings
                    ADD COLUMN paused boolean,
                    ADD COLUMN interval_days integer,
                    ADD COLUMN remind_revisited boolean,
                    ADD COLUMN revisited_interval_days integer,
                    ADD COLUMN last_reminded_at timestamp with time zone;
                UPDATE connection_settings s
                SET paused = FALSE,
                    interval_days = r.interval_days,
                    remind_revisited = r.remind_revisited,
                    revisited_interval_days = r.revisited_interval_days
                FROM connections c
                JOIN reminder_settings r ON r.user_id = c.user_id
                WHERE c.id = s.connection_id;
                ALTER TABLE connection_settings
                    ALTER COLUMN paused SET NOT NULL,
                    ALTER COLUMN interval_days SET NOT NULL,
                    ALTER COLUMN remind_revisited SET NOT NULL,
                    ALTER COLUMN revisited_interval_days SET NOT NULL,
                    ADD CONSTRAINT ck_connection_settings_interval CHECK (interval_days BETWEEN 1 AND 365),
                    ADD CONSTRAINT ck_connection_settings_revisited_interval CHECK (revisited_interval_days BETWEEN 1 AND 365);

                -- Takes the checks and the index on these columns along.
                ALTER TABLE reminder_settings
                    DROP COLUMN notification_times, DROP COLUMN bookmarks_per_reminder, DROP COLUMN next_slot_at,
                    DROP COLUMN interval_days, DROP COLUMN remind_revisited, DROP COLUMN revisited_interval_days;

                DROP INDEX ix_items_queue;
                CREATE INDEX ix_items_queue ON items (connection_id, postponed_until, next_due_at)
                    WHERE removed_at IS NULL AND muted_at IS NULL;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder) =>
            throw new NotSupportedException("The old layout cannot hold several schedules. Restore a backup instead.");
    }
}

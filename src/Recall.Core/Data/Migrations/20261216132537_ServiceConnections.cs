using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Recall.Core.Data.Migrations
{
    /// <summary>
    /// Separates accounts from the service they came from. Written by hand: the generated version would have dropped and
    /// recreated the tables, and with them every user's reminder history. MigrationTests compares the outcome with the model.
    /// </summary>
    public partial class ServiceConnections : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                CREATE TABLE connections (
                    id uuid NOT NULL,
                    user_id uuid NOT NULL,
                    service character varying(40) NOT NULL,
                    external_account_id character varying(200) NOT NULL,
                    status character varying(20) NOT NULL,
                    created_at timestamp with time zone NOT NULL,
                    protected_access_token text NOT NULL,
                    protected_refresh_token text NOT NULL,
                    access_token_expires_at timestamp with time zone NOT NULL,
                    CONSTRAINT "PK_connections" PRIMARY KEY (id),
                    CONSTRAINT "AK_connections_id_user_id" UNIQUE (id, user_id),
                    CONSTRAINT "FK_connections_users_user_id" FOREIGN KEY (user_id) REFERENCES users (id) ON DELETE CASCADE
                );
                INSERT INTO connections
                SELECT gen_random_uuid(), c.user_id, 'raindrop', u.raindrop_user_id::text, c.status, u.created_at,
                       c.protected_access_token, c.protected_refresh_token, c.access_token_expires_at
                FROM raindrop_connections c
                JOIN users u ON u.id = c.user_id;
                CREATE UNIQUE INDEX "IX_connections_service_external_account_id" ON connections (service, external_account_id);
                CREATE UNIQUE INDEX "IX_connections_user_id_service" ON connections (user_id, service);

                CREATE TABLE raindrop_state (
                    connection_id uuid NOT NULL,
                    revisited_collection_id bigint,
                    change_marker character varying(64),
                    last_full_sync_at timestamp with time zone,
                    scan_id uuid,
                    scan_next_page integer NOT NULL,
                    CONSTRAINT "PK_raindrop_state" PRIMARY KEY (connection_id),
                    CONSTRAINT "FK_raindrop_state_connections_connection_id" FOREIGN KEY (connection_id) REFERENCES connections (id) ON DELETE CASCADE
                );
                INSERT INTO raindrop_state
                SELECT n.id, c.revisited_collection_id, s.change_marker, s.last_full_sync_at, s.scan_id, s.scan_next_page
                FROM connections n
                JOIN raindrop_connections c ON c.user_id = n.user_id
                JOIN sync_states s ON s.user_id = n.user_id;

                -- One sync state per connection instead of per user. Dropping user_id takes its keys along.
                ALTER TABLE sync_states ADD COLUMN connection_id uuid;
                UPDATE sync_states s SET connection_id = c.id FROM connections c WHERE c.user_id = s.user_id;
                ALTER TABLE sync_states
                    DROP COLUMN user_id, DROP COLUMN change_marker, DROP COLUMN last_full_sync_at,
                    DROP COLUMN scan_id, DROP COLUMN scan_next_page,
                    ALTER COLUMN connection_id SET NOT NULL,
                    ADD CONSTRAINT "PK_sync_states" PRIMARY KEY (connection_id),
                    ADD CONSTRAINT "FK_sync_states_connections_connection_id" FOREIGN KEY (connection_id) REFERENCES connections (id) ON DELETE CASCADE;
                ALTER TABLE sync_states RENAME COLUMN remote_count TO expected_items;

                ALTER TABLE bookmarks RENAME TO items;
                ALTER TABLE items RENAME CONSTRAINT "PK_bookmarks" TO "PK_items";
                ALTER TABLE items RENAME COLUMN raindrop_id TO external_id;
                ALTER TABLE items RENAME COLUMN collection_id TO collection_ref;
                ALTER TABLE items RENAME COLUMN move_requested_at TO mirror_requested_at;
                ALTER TABLE items RENAME COLUMN move_next_attempt_at TO mirror_next_attempt_at;
                ALTER TABLE items RENAME COLUMN move_attempts TO mirror_attempts;
                ALTER INDEX ix_bookmarks_queue RENAME TO ix_items_queue;
                ALTER INDEX ix_bookmarks_pending_move RENAME TO ix_items_pending_mirror;
                DROP INDEX "IX_bookmarks_user_id_raindrop_id";
                ALTER TABLE items
                    DROP CONSTRAINT "FK_bookmarks_users_user_id",
                    ALTER COLUMN external_id TYPE character varying(200),
                    ALTER COLUMN collection_ref TYPE character varying(200),
                    ALTER COLUMN collection_ref DROP NOT NULL,
                    ADD COLUMN connection_id uuid,
                    ADD COLUMN kind character varying(20),
                    ADD COLUMN is_revisited boolean;
                UPDATE items i
                SET connection_id = c.id,
                    kind = 'Bookmark',
                    is_revisited = i.mirror_requested_at IS NOT NULL
                        OR COALESCE(i.collection_ref = r.revisited_collection_id::text, FALSE)
                FROM connections c
                JOIN raindrop_state r ON r.connection_id = c.id
                WHERE c.user_id = i.user_id;
                ALTER TABLE items
                    ALTER COLUMN connection_id SET NOT NULL,
                    ALTER COLUMN kind SET NOT NULL,
                    ALTER COLUMN is_revisited SET NOT NULL,
                    ADD CONSTRAINT "FK_items_connections_connection_id_user_id" FOREIGN KEY (connection_id, user_id) REFERENCES connections (id, user_id) ON DELETE CASCADE;
                CREATE UNIQUE INDEX "IX_items_connection_id_external_id" ON items (connection_id, external_id);
                CREATE INDEX "IX_items_connection_id_user_id" ON items (connection_id, user_id);

                ALTER TABLE reminders RENAME COLUMN bookmark_id TO item_id;
                ALTER TABLE reminders RENAME CONSTRAINT "FK_reminders_bookmarks_bookmark_id" TO "FK_reminders_items_item_id";
                ALTER INDEX "IX_reminders_bookmark_id" RENAME TO "IX_reminders_item_id";
                ALTER INDEX "IX_reminders_user_id_slot_at_bookmark_id" RENAME TO "IX_reminders_user_id_slot_at_item_id";

                DROP TABLE raindrop_connections;
                ALTER TABLE users DROP COLUMN raindrop_user_id;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder) =>
            throw new NotSupportedException("Users may have connections the old layout cannot hold. Restore a backup instead.");
    }
}

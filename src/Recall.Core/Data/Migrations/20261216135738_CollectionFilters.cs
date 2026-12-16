using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Recall.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class CollectionFilters : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "collections",
                columns: table => new
                {
                    connection_id = table.Column<Guid>(type: "uuid", nullable: false),
                    @ref = table.Column<string>(name: "ref", type: "character varying(200)", maxLength: 200, nullable: false),
                    parent_ref = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    title = table.Column<string>(type: "text", nullable: false),
                    excluded = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_collections", x => new { x.connection_id, x.@ref });
                    table.ForeignKey(
                        name: "FK_collections_connections_connection_id",
                        column: x => x.connection_id,
                        principalTable: "connections",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "connection_settings",
                columns: table => new
                {
                    connection_id = table.Column<Guid>(type: "uuid", nullable: false),
                    include_new_collections = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_connection_settings", x => x.connection_id);
                    table.ForeignKey(
                        name: "FK_connection_settings_connections_connection_id",
                        column: x => x.connection_id,
                        principalTable: "connections",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            // Without its marker Raindrop counts as changed, so the next sync reads the collections instead of waiting
            // for the user to change something.
            migrationBuilder.Sql("""
                INSERT INTO connection_settings (connection_id, include_new_collections) SELECT id, TRUE FROM connections;
                UPDATE raindrop_state SET change_marker = NULL;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "collections");

            migrationBuilder.DropTable(
                name: "connection_settings");
        }
    }
}

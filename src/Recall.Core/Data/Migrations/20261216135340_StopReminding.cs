using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Recall.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class StopReminding : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_items_queue",
                table: "items");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "muted_at",
                table: "items",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_items_queue",
                table: "items",
                columns: new[] { "user_id", "postponed_until", "next_due_at" },
                filter: "removed_at IS NULL AND muted_at IS NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_items_queue",
                table: "items");

            migrationBuilder.DropColumn(
                name: "muted_at",
                table: "items");

            migrationBuilder.CreateIndex(
                name: "ix_items_queue",
                table: "items",
                columns: new[] { "user_id", "postponed_until", "next_due_at" },
                filter: "removed_at IS NULL");
        }
    }
}

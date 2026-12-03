using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Outbox.Samples.EntityFrameworkCore.Migrations
{
    /// <inheritdoc />
    public partial class AddOutboxSequencing : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "OrderingKey",
                schema: "outbox",
                table: "OutboxMessages",
                type: "nvarchar(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "SequenceGroupId",
                schema: "outbox",
                table: "OutboxMessages",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "SequenceNumber",
                schema: "outbox",
                table: "OutboxMessages",
                type: "bigint",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "OutboxMessagesSequenceCounter",
                schema: "outbox",
                columns: table => new
                {
                    SequenceGroupId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    SequenceKey = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    LastNumber = table.Column<long>(type: "bigint", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OutboxMessagesSequenceCounter", x => x.SequenceGroupId);
                });

            migrationBuilder.CreateIndex(
                name: "IX_OutboxMessages_Sequence",
                schema: "outbox",
                table: "OutboxMessages",
                columns: new[] { "SequenceGroupId", "Destination", "SequenceNumber" },
                filter: "[SequenceGroupId] IS NOT NULL AND [Status] IN (0, 1, 2, 4)")
                .Annotation("SqlServer:Include", new[] { "Status" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "OutboxMessagesSequenceCounter",
                schema: "outbox");

            migrationBuilder.DropIndex(
                name: "IX_OutboxMessages_Sequence",
                schema: "outbox",
                table: "OutboxMessages");

            migrationBuilder.DropColumn(
                name: "OrderingKey",
                schema: "outbox",
                table: "OutboxMessages");

            migrationBuilder.DropColumn(
                name: "SequenceGroupId",
                schema: "outbox",
                table: "OutboxMessages");

            migrationBuilder.DropColumn(
                name: "SequenceNumber",
                schema: "outbox",
                table: "OutboxMessages");
        }
    }
}

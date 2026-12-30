using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MessageService.Data.Data.Migrations.SqlServer
{
    /// <inheritdoc />
    public partial class AddMessageChanges : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "ChangeSeq",
                table: "GroupMessages",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "EditedAt",
                table: "GroupMessages",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "UnsentAt",
                table: "GroupMessages",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "PendingMessageChanges",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    GroupId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    LineMessageId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    Kind = table.Column<int>(type: "int", nullable: false),
                    EventTimestamp = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    Text = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    ReceivedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PendingMessageChanges", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_GroupMessages_GroupId_ChangeSeq",
                table: "GroupMessages",
                columns: new[] { "GroupId", "ChangeSeq" });

            migrationBuilder.CreateIndex(
                name: "IX_PendingMessageChanges_GroupId_LineMessageId_Kind",
                table: "PendingMessageChanges",
                columns: new[] { "GroupId", "LineMessageId", "Kind" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "PendingMessageChanges");

            migrationBuilder.DropIndex(
                name: "IX_GroupMessages_GroupId_ChangeSeq",
                table: "GroupMessages");

            migrationBuilder.DropColumn(
                name: "ChangeSeq",
                table: "GroupMessages");

            migrationBuilder.DropColumn(
                name: "EditedAt",
                table: "GroupMessages");

            migrationBuilder.DropColumn(
                name: "UnsentAt",
                table: "GroupMessages");
        }
    }
}

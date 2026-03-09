using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MusicGenBot.DAL.Migrations
{
    /// <inheritdoc />
    public partial class AddPromptMaxLengthAndStatusIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<string>(
                name: "Prompt",
                table: "MusicRequests",
                type: "nvarchar(2000)",
                maxLength: 2000,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "nvarchar(max)");

            migrationBuilder.CreateIndex(
                name: "IX_MusicRequests_Status",
                table: "MusicRequests",
                column: "Status");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_MusicRequests_Status",
                table: "MusicRequests");

            migrationBuilder.AlterColumn<string>(
                name: "Prompt",
                table: "MusicRequests",
                type: "nvarchar(max)",
                nullable: false,
                oldClrType: typeof(string),
                oldType: "nvarchar(2000)",
                oldMaxLength: 2000);
        }
    }
}

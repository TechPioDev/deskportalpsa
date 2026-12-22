using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Desk.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AssistantClaudeProvider : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ClaudeCredentialSecretRef",
                table: "assistant_settings",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Provider",
                table: "assistant_settings",
                type: "character varying(20)",
                maxLength: 20,
                nullable: false,
                defaultValue: "gemini");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ClaudeCredentialSecretRef",
                table: "assistant_settings");

            migrationBuilder.DropColumn(
                name: "Provider",
                table: "assistant_settings");
        }
    }
}

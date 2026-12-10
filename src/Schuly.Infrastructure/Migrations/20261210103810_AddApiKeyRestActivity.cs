using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Schuly.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddApiKeyRestActivity : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Method",
                table: "McpActivities",
                type: "character varying(10)",
                maxLength: 10,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RoutePattern",
                table: "McpActivities",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "StatusCode",
                table: "McpActivities",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Surface",
                table: "McpActivities",
                type: "character varying(10)",
                maxLength: 10,
                nullable: false,
                defaultValue: "Mcp");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Method",
                table: "McpActivities");

            migrationBuilder.DropColumn(
                name: "RoutePattern",
                table: "McpActivities");

            migrationBuilder.DropColumn(
                name: "StatusCode",
                table: "McpActivities");

            migrationBuilder.DropColumn(
                name: "Surface",
                table: "McpActivities");
        }
    }
}

using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Schuly.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class ReplaceMcpDcrWithClientMetadata : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Clean cut: every client so far registered itself through dynamic client registration. Those clients, their grants and everything issued under them go;
            // users connect their apps again. Tokens without a grant (Helply's internal ones) and API keys are untouched.
            migrationBuilder.Sql("""
                DELETE FROM "McpActivities" WHERE "McpGrantId" IN (SELECT g."Id" FROM "McpGrants" g JOIN "McpOAuthClients" c ON c."Id" = g."McpOAuthClientId" WHERE c."ClientId" NOT LIKE 'https://%');
                DELETE FROM "McpTokens" WHERE "McpGrantId" IN (SELECT g."Id" FROM "McpGrants" g JOIN "McpOAuthClients" c ON c."Id" = g."McpOAuthClientId" WHERE c."ClientId" NOT LIKE 'https://%');
                DELETE FROM "McpAuthorizationCodes" WHERE "McpGrantId" IN (SELECT g."Id" FROM "McpGrants" g JOIN "McpOAuthClients" c ON c."Id" = g."McpOAuthClientId" WHERE c."ClientId" NOT LIKE 'https://%');
                DELETE FROM "McpGrants" WHERE "McpOAuthClientId" IN (SELECT "Id" FROM "McpOAuthClients" WHERE "ClientId" NOT LIKE 'https://%');
                DELETE FROM "McpOAuthClients" WHERE "ClientId" NOT LIKE 'https://%';
                """);

            migrationBuilder.DropIndex(
                name: "IX_McpOAuthClients_RegistrationIpHash_CreatedAt",
                table: "McpOAuthClients");

            migrationBuilder.DropColumn(
                name: "RegistrationIpHash",
                table: "McpOAuthClients");

            migrationBuilder.DropColumn(
                name: "SoftwareId",
                table: "McpOAuthClients");

            migrationBuilder.DropColumn(
                name: "SoftwareVersion",
                table: "McpOAuthClients");

            migrationBuilder.AlterColumn<string>(
                name: "ClientId",
                table: "McpOAuthClients",
                type: "character varying(2048)",
                maxLength: 2048,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "character varying(64)",
                oldMaxLength: 64);

            migrationBuilder.AddColumn<string>(
                name: "LogoUri",
                table: "McpOAuthClients",
                type: "character varying(2000)",
                maxLength: 2000,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "MetadataExpiresAt",
                table: "McpOAuthClients",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "MetadataFetchedAt",
                table: "McpOAuthClients",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "LogoUri",
                table: "McpOAuthClients");

            migrationBuilder.DropColumn(
                name: "MetadataExpiresAt",
                table: "McpOAuthClients");

            migrationBuilder.DropColumn(
                name: "MetadataFetchedAt",
                table: "McpOAuthClients");

            migrationBuilder.AlterColumn<string>(
                name: "ClientId",
                table: "McpOAuthClients",
                type: "character varying(64)",
                maxLength: 64,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "character varying(2048)",
                oldMaxLength: 2048);

            migrationBuilder.AddColumn<string>(
                name: "RegistrationIpHash",
                table: "McpOAuthClients",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SoftwareId",
                table: "McpOAuthClients",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SoftwareVersion",
                table: "McpOAuthClients",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_McpOAuthClients_RegistrationIpHash_CreatedAt",
                table: "McpOAuthClients",
                columns: new[] { "RegistrationIpHash", "CreatedAt" });
        }
    }
}

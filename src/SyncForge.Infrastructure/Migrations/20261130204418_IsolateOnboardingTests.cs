using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SyncForge.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class IsolateOnboardingTests : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_IntegrationTransactions_PartnerId_Type_Hash",
                table: "IntegrationTransactions");

            migrationBuilder.AddColumn<bool>(
                name: "IsTest",
                table: "IntegrationTransactions",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateIndex(
                name: "IX_IntegrationTransactions_PartnerId_Type_Hash",
                table: "IntegrationTransactions",
                columns: new[] { "PartnerId", "Type", "Hash" },
                unique: true,
                filter: "[IsTest] = 0");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_IntegrationTransactions_PartnerId_Type_Hash",
                table: "IntegrationTransactions");

            migrationBuilder.DropColumn(
                name: "IsTest",
                table: "IntegrationTransactions");

            migrationBuilder.CreateIndex(
                name: "IX_IntegrationTransactions_PartnerId_Type_Hash",
                table: "IntegrationTransactions",
                columns: new[] { "PartnerId", "Type", "Hash" },
                unique: true);
        }
    }
}

using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SyncForge.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class OutboundDeliveryRecovery : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "DeliveryAttempts",
                table: "IntegrationTransactions",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "DeliveryDeadLetterFrom",
                table: "IntegrationTransactions",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DeliveryErrorCode",
                table: "IntegrationTransactions",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "NextDeliveryAt",
                table: "IntegrationTransactions",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_IntegrationTransactions_PartnerId_Status_NextDeliveryAt",
                table: "IntegrationTransactions",
                columns: new[] { "PartnerId", "Status", "NextDeliveryAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_IntegrationTransactions_PartnerId_Status_NextDeliveryAt",
                table: "IntegrationTransactions");

            migrationBuilder.DropColumn(
                name: "DeliveryAttempts",
                table: "IntegrationTransactions");

            migrationBuilder.DropColumn(
                name: "DeliveryDeadLetterFrom",
                table: "IntegrationTransactions");

            migrationBuilder.DropColumn(
                name: "DeliveryErrorCode",
                table: "IntegrationTransactions");

            migrationBuilder.DropColumn(
                name: "NextDeliveryAt",
                table: "IntegrationTransactions");
        }
    }
}

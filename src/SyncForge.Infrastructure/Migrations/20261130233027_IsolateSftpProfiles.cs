using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SyncForge.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class IsolateSftpProfiles : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<string>(
                name: "EndpointKey",
                table: "TradingPartners",
                type: "nvarchar(40)",
                maxLength: 40,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "nvarchar(max)",
                oldNullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_TradingPartners_EndpointKey",
                table: "TradingPartners",
                column: "EndpointKey",
                unique: true,
                filter: "[EndpointKey] IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_TradingPartners_EndpointKey",
                table: "TradingPartners");

            migrationBuilder.AlterColumn<string>(
                name: "EndpointKey",
                table: "TradingPartners",
                type: "nvarchar(max)",
                nullable: true,
                oldClrType: typeof(string),
                oldType: "nvarchar(40)",
                oldMaxLength: 40,
                oldNullable: true);
        }
    }
}

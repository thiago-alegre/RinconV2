using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Rincon.DataAccess.Migrations
{
    /// <inheritdoc />
    public partial class AddIdempotentProductAndAccountCreates : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "OperationId",
                table: "Products",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "OperationId",
                table: "PersonalAccounts",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Products_OperationId",
                table: "Products",
                column: "OperationId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PersonalAccounts_OperationId",
                table: "PersonalAccounts",
                column: "OperationId",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Products_OperationId",
                table: "Products");

            migrationBuilder.DropIndex(
                name: "IX_PersonalAccounts_OperationId",
                table: "PersonalAccounts");

            migrationBuilder.DropColumn(
                name: "OperationId",
                table: "Products");

            migrationBuilder.DropColumn(
                name: "OperationId",
                table: "PersonalAccounts");
        }
    }
}

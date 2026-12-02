using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using SMGS.Infrastructure.Data;

namespace SMGS.Infrastructure.Migrations;

[DbContext(typeof(ApplicationDbContext))]
[Migration("20261202140000_AddCheckoutRequestIdempotency")]
public class AddCheckoutRequestIdempotency : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>(
            name: "CheckoutRequestId",
            table: "purchase_orders",
            type: "uuid",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "CheckoutRequestHash",
            table: "purchase_orders",
            type: "character varying(64)",
            maxLength: 64,
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_purchase_orders_BuyerId_CheckoutRequestId",
            table: "purchase_orders",
            columns: new[] { "BuyerId", "CheckoutRequestId" },
            unique: true,
            filter: "\"CheckoutRequestId\" IS NOT NULL");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_purchase_orders_BuyerId_CheckoutRequestId",
            table: "purchase_orders");

        migrationBuilder.DropColumn(name: "CheckoutRequestId", table: "purchase_orders");
        migrationBuilder.DropColumn(name: "CheckoutRequestHash", table: "purchase_orders");
    }
}

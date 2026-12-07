using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using SMGS.Infrastructure.Data;

namespace SMGS.Infrastructure.Migrations;

[DbContext(typeof(ApplicationDbContext))]
[Migration("20261207020000_AddVoucherExpiry")]
public class AddVoucherExpiry : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateOnly>("RedeemThrough", "voucher_offers", type: "date", nullable: true);
        migrationBuilder.AddColumn<int>("ValidDays", "voucher_offers", type: "integer", nullable: true);
        migrationBuilder.AddColumn<DateTime>("ExpiresAt", "redeemed_vouchers", type: "timestamp with time zone", nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn("RedeemThrough", "voucher_offers");
        migrationBuilder.DropColumn("ValidDays", "voucher_offers");
        migrationBuilder.DropColumn("ExpiresAt", "redeemed_vouchers");
    }
}

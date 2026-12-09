using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using SMGS.Infrastructure.Data;

namespace SMGS.Infrastructure.Migrations;

[DbContext(typeof(ApplicationDbContext))]
[Migration("20261209103000_AddTourStateAndMaintenanceHandling")]
public class AddTourStateAndMaintenanceHandling : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>("UnavailableReason", "artifacts", type: "character varying(500)", maxLength: 500, nullable: true);
        migrationBuilder.AddColumn<DateTime>("ExpectedReturnAt", "artifacts", type: "timestamp with time zone", nullable: true);

        migrationBuilder.AddColumn<string>("OperationalStatus", "tours", type: "character varying(20)", maxLength: 20, nullable: false, defaultValue: "active");

        migrationBuilder.AddColumn<Guid>("WithdrawnBy", "tour_versions", type: "uuid", nullable: true);
        migrationBuilder.AddColumn<DateTime>("WithdrawnAt", "tour_versions", type: "timestamp with time zone", nullable: true);
        migrationBuilder.AddColumn<string>("WithdrawReason", "tour_versions", type: "character varying(1000)", maxLength: 1000, nullable: true);

        migrationBuilder.AddColumn<string>("CompletionType", "visits", type: "character varying(30)", maxLength: 30, nullable: true);
        migrationBuilder.AddColumn<string>("EndReason", "visits", type: "character varying(30)", maxLength: 30, nullable: true);

        migrationBuilder.AddColumn<string>("Status", "visit_items", type: "character varying(20)", maxLength: 20, nullable: false, defaultValue: "visited");
        migrationBuilder.AddColumn<string>("ExemptReason", "visit_items", type: "character varying(500)", maxLength: 500, nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn("UnavailableReason", "artifacts");
        migrationBuilder.DropColumn("ExpectedReturnAt", "artifacts");

        migrationBuilder.DropColumn("OperationalStatus", "tours");

        migrationBuilder.DropColumn("WithdrawnBy", "tour_versions");
        migrationBuilder.DropColumn("WithdrawnAt", "tour_versions");
        migrationBuilder.DropColumn("WithdrawReason", "tour_versions");

        migrationBuilder.DropColumn("CompletionType", "visits");
        migrationBuilder.DropColumn("EndReason", "visits");

        migrationBuilder.DropColumn("Status", "visit_items");
        migrationBuilder.DropColumn("ExemptReason", "visit_items");
    }
}

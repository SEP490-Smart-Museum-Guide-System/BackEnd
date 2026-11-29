using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using SMGS.Infrastructure.Data;

namespace SMGS.Infrastructure.Migrations;

[DbContext(typeof(ApplicationDbContext))]
[Migration("20261129180000_AddVisitorHomeEnglish")]
public class AddVisitorHomeEnglish : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
        => migrationBuilder.Sql("""ALTER TABLE "visitor_home" ADD COLUMN IF NOT EXISTS "TitleEn" text;""");

    protected override void Down(MigrationBuilder migrationBuilder)
        => migrationBuilder.DropColumn("TitleEn", "visitor_home");
}

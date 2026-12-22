using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using SMGS.Infrastructure.Data;

namespace SMGS.Infrastructure.Migrations;

[DbContext(typeof(ApplicationDbContext))]
[Migration("20261215020000_AddGalleryExpectedEnd")]
public class AddGalleryExpectedEnd : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE gallery_maintenance ADD COLUMN expected_end timestamptz
            CHECK (expected_end IS NULL OR expected_end > started_at);
        """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("ALTER TABLE gallery_maintenance DROP COLUMN expected_end;");
}

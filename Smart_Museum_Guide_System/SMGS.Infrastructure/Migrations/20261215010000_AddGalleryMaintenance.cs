using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using SMGS.Infrastructure.Data;

namespace SMGS.Infrastructure.Migrations;

[DbContext(typeof(ApplicationDbContext))]
[Migration("20261215010000_AddGalleryMaintenance")]
public class AddGalleryMaintenance : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE gallery_maintenance (
            gallery_id integer PRIMARY KEY REFERENCES galleries("Id") ON DELETE RESTRICT,
            museum_id integer NOT NULL REFERENCES museums("Id") ON DELETE CASCADE,
            emergency boolean NOT NULL,
            reason varchar(300) NOT NULL,
            started_at timestamptz NOT NULL,
            started_by uuid NOT NULL,
            restore_ids integer[] NOT NULL
        );
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        UPDATE artifacts a SET "IsActive" = true, "UnavailableReason" = NULL
        FROM gallery_maintenance m WHERE a."GalleryId" = m.gallery_id AND a."Id" = ANY(m.restore_ids);
        DROP TABLE gallery_maintenance;
        """);
}

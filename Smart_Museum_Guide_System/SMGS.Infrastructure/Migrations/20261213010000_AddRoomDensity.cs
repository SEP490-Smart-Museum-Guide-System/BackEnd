using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using SMGS.Infrastructure.Data;

namespace SMGS.Infrastructure.Migrations;

[DbContext(typeof(ApplicationDbContext))]
[Migration("20261213010000_AddRoomDensity")]
public class AddRoomDensity : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE room_density_limits (
            museum_id integer NOT NULL REFERENCES museums("Id") ON DELETE CASCADE,
            gallery_id integer REFERENCES galleries("Id") ON DELETE CASCADE,
            medium integer NOT NULL CHECK (medium > 0),
            high integer NOT NULL CHECK (high > medium),
            UNIQUE NULLS NOT DISTINCT (museum_id, gallery_id)
        );
        CREATE TABLE room_confirmations (
            user_id uuid PRIMARY KEY REFERENCES "Users"("Id") ON DELETE CASCADE,
            museum_id integer NOT NULL REFERENCES museums("Id") ON DELETE CASCADE,
            gallery_id integer NOT NULL REFERENCES galleries("Id") ON DELETE CASCADE,
            observed_at timestamptz NOT NULL
        );
        CREATE INDEX ix_density_qr_time ON recognition_history ("RecognizedAt") WHERE "ConfirmedQrScan" AND "IsSuccess";
        CREATE INDEX ix_density_checkpoint_time ON museum_presence ("MuseumId","ObservedAt");
        CREATE INDEX ix_density_manual_time ON room_confirmations (museum_id, observed_at);
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DROP TABLE room_confirmations, room_density_limits;
        DROP INDEX ix_density_qr_time, ix_density_checkpoint_time;
        """);
}

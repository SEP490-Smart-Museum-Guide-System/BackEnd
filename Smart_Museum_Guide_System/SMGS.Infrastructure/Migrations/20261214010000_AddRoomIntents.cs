using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using SMGS.Infrastructure.Data;

namespace SMGS.Infrastructure.Migrations;

[DbContext(typeof(ApplicationDbContext))]
[Migration("20261214010000_AddRoomIntents")]
public class AddRoomIntents : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE room_intents (
            user_id uuid PRIMARY KEY REFERENCES "Users"("Id") ON DELETE CASCADE,
            museum_id integer NOT NULL REFERENCES museums("Id") ON DELETE CASCADE,
            gallery_id integer NOT NULL REFERENCES galleries("Id") ON DELETE CASCADE,
            token uuid NOT NULL,
            started_at timestamptz NOT NULL
        );
        CREATE INDEX ix_room_intents_active ON room_intents(museum_id, started_at);
        """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("DROP TABLE room_intents;");
}

using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using SMGS.Infrastructure.Data;

namespace SMGS.Infrastructure.Migrations;

[DbContext(typeof(ApplicationDbContext))]
[Migration("20261129170000_AddArtifactCreatorAndLimitContentHistory")]
public class AddArtifactCreatorAndLimitContentHistory : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>("CreatedBy", "artifacts", type: "uuid", nullable: true);
        migrationBuilder.Sql("""
            WITH ranked AS (
                SELECT "Id", ROW_NUMBER() OVER (
                    PARTITION BY "ArtifactContentId" ORDER BY "VersionNo" DESC
                ) AS history_rank
                FROM artifact_content_versions
                WHERE "Status" = 'archived'
            )
            DELETE FROM artifact_content_versions AS version
            USING ranked
            WHERE version."Id" = ranked."Id" AND ranked.history_rank > 1
                AND NOT EXISTS (SELECT 1 FROM content_notification_events WHERE "VersionId" = version."Id");
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
        => migrationBuilder.DropColumn("CreatedBy", "artifacts");
}

using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using SMGS.Infrastructure.Data;

namespace SMGS.Infrastructure.Migrations;

[DbContext(typeof(ApplicationDbContext))]
[Migration("20261129090000_ContentSubmissionId")]
public class ContentSubmissionId : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>(name: "SubmissionId", table: "artifact_content_versions", type: "uuid", nullable: true);
        migrationBuilder.CreateIndex(name: "IX_artifact_content_versions_CreatedBy_SubmissionId", table: "artifact_content_versions",
            columns: new[] { "CreatedBy", "SubmissionId" }, unique: true);
        migrationBuilder.Sql("""
            CREATE TABLE content_notification_events (
                "Id" bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                "VersionId" integer NOT NULL REFERENCES artifact_content_versions ("Id") ON DELETE RESTRICT,
                "Kind" varchar(50) NOT NULL,
                "ActorId" uuid NOT NULL,
                "CreatedAt" timestamp with time zone NOT NULL
            );
            CREATE INDEX "IX_content_notification_events_VersionId" ON content_notification_events ("VersionId");
            """);
    }
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable("content_notification_events");
        migrationBuilder.DropIndex(name: "IX_artifact_content_versions_CreatedBy_SubmissionId", table: "artifact_content_versions");
        migrationBuilder.DropColumn(name: "SubmissionId", table: "artifact_content_versions");
    }
}

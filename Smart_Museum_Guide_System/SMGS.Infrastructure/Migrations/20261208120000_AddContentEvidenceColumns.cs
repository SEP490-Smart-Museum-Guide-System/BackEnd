using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using SMGS.Infrastructure.Data;

namespace SMGS.Infrastructure.Migrations;

[DbContext(typeof(ApplicationDbContext))]
[Migration("20261208120000_AddContentEvidenceColumns")]
public class AddContentEvidenceColumns : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>("EvidenceFileUrl", "artifact_content_versions", type: "character varying(1000)", maxLength: 1000, nullable: true);
        migrationBuilder.AddColumn<string>("EvidenceFileName", "artifact_content_versions", type: "character varying(255)", maxLength: 255, nullable: true);
        migrationBuilder.AddColumn<string>("EvidenceLocation", "artifact_content_versions", type: "character varying(500)", maxLength: 500, nullable: true);
        migrationBuilder.AddColumn<string>("EvidenceExcerpt", "artifact_content_versions", type: "text", nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn("EvidenceFileUrl", "artifact_content_versions");
        migrationBuilder.DropColumn("EvidenceFileName", "artifact_content_versions");
        migrationBuilder.DropColumn("EvidenceLocation", "artifact_content_versions");
        migrationBuilder.DropColumn("EvidenceExcerpt", "artifact_content_versions");
    }
}

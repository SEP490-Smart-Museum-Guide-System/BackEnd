using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using SMGS.Infrastructure.Data;

namespace SMGS.Infrastructure.Migrations;

[DbContext(typeof(ApplicationDbContext))]
[Migration("20261129170000_AddComplaintStatusHistory")]
public class AddComplaintStatusHistory : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE IF NOT EXISTS complaint_status_histories (
            "Id" integer GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
            "ComplaintId" integer NOT NULL REFERENCES complaints ("Id") ON DELETE CASCADE,
            "FromStatus" character varying(20),
            "ToStatus" character varying(20) NOT NULL,
            "ChangedBy" uuid NOT NULL,
            "Note" character varying(2000),
            "ChangedAt" timestamptz NOT NULL DEFAULT now()
        );
        CREATE INDEX IF NOT EXISTS "IX_complaint_status_histories_ComplaintId_ChangedAt"
            ON complaint_status_histories ("ComplaintId", "ChangedAt");
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DROP TABLE IF EXISTS complaint_status_histories;
        """);
}

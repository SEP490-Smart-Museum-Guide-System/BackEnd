using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using SMGS.Infrastructure.Data;

namespace SMGS.Infrastructure.Migrations;

[DbContext(typeof(ApplicationDbContext))]
[Migration("20261129190000_AddReportRequests")]
public class AddReportRequests : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE IF NOT EXISTS report_requests (
            "Id" uuid PRIMARY KEY,
            "MuseumId" integer NOT NULL,
            "ReportType" character varying(30) NOT NULL,
            "Format" character varying(20) NOT NULL,
            "FromUtc" timestamptz NOT NULL,
            "ToUtc" timestamptz NOT NULL,
            "FiltersJson" character varying(1000),
            "Status" character varying(20) NOT NULL DEFAULT 'Requested',
            "RequestedBy" uuid NOT NULL,
            "ErrorMessage" character varying(1000),
            "CreatedAt" timestamptz NOT NULL DEFAULT now(),
            "CompletedAt" timestamptz
        );
        CREATE INDEX IF NOT EXISTS "IX_report_requests_MuseumId_CreatedAt"
            ON report_requests ("MuseumId", "CreatedAt");
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DROP TABLE IF EXISTS report_requests;
        """);
}

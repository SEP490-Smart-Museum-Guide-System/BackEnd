using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using SMGS.Infrastructure.Data;

namespace SMGS.Infrastructure.Migrations;

[DbContext(typeof(ApplicationDbContext))]
[Migration("20261129180000_AddAiMonitoringAndIncidents")]
public class AddAiMonitoringAndIncidents : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE IF NOT EXISTS ai_execution_events (
            "Id" bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
            "Service" character varying(40) NOT NULL,
            "Action" character varying(80) NOT NULL,
            "Status" character varying(20) NOT NULL,
            "MuseumId" integer,
            "ArtifactId" integer,
            "UserId" uuid,
            "LatencyMs" integer NOT NULL DEFAULT 0,
            "Summary" character varying(500) NOT NULL,
            "Detail" character varying(2000),
            "CreatedAt" timestamptz NOT NULL DEFAULT now()
        );
        CREATE INDEX IF NOT EXISTS "IX_ai_execution_events_CreatedAt_Service_Status"
            ON ai_execution_events ("CreatedAt", "Service", "Status");
        CREATE INDEX IF NOT EXISTS "IX_ai_execution_events_MuseumId_CreatedAt"
            ON ai_execution_events ("MuseumId", "CreatedAt");

        CREATE TABLE IF NOT EXISTS operational_incidents (
            "Id" integer GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
            "Category" character varying(40) NOT NULL,
            "Severity" character varying(20) NOT NULL,
            "Status" character varying(20) NOT NULL DEFAULT 'Open',
            "MuseumId" integer,
            "ArtifactId" integer,
            "AiEventId" bigint,
            "Title" character varying(300) NOT NULL,
            "Description" character varying(4000) NOT NULL,
            "CreatedBy" uuid,
            "AssignedTo" uuid,
            "ResolutionNote" character varying(2000),
            "CreatedAt" timestamptz NOT NULL DEFAULT now(),
            "UpdatedAt" timestamptz,
            "ResolvedAt" timestamptz
        );
        CREATE INDEX IF NOT EXISTS "IX_operational_incidents_Status_CreatedAt"
            ON operational_incidents ("Status", "CreatedAt");
        CREATE INDEX IF NOT EXISTS "IX_operational_incidents_MuseumId_Status"
            ON operational_incidents ("MuseumId", "Status");

        CREATE TABLE IF NOT EXISTS incident_status_histories (
            "Id" integer GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
            "IncidentId" integer NOT NULL REFERENCES operational_incidents ("Id") ON DELETE CASCADE,
            "FromStatus" character varying(20),
            "ToStatus" character varying(20) NOT NULL,
            "ChangedBy" uuid NOT NULL,
            "Note" character varying(2000),
            "ChangedAt" timestamptz NOT NULL DEFAULT now()
        );
        CREATE INDEX IF NOT EXISTS "IX_incident_status_histories_IncidentId_ChangedAt"
            ON incident_status_histories ("IncidentId", "ChangedAt");
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DROP TABLE IF EXISTS incident_status_histories;
        DROP TABLE IF EXISTS operational_incidents;
        DROP TABLE IF EXISTS ai_execution_events;
        """);
}

using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Tokueue.Data.Postgres.Migrations;

/// <inheritdoc />
public partial class _20261206193327_PublicStatus : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "StatusAdmissions",
            columns: table => new
            {
                SubmissionId = table.Column<Guid>(type: "uuid", nullable: false),
                AcceptedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                Source = table.Column<string>(type: "text", nullable: false),
                Outcome = table.Column<string>(type: "text", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_StatusAdmissions", x => x.SubmissionId);
            });

        migrationBuilder.CreateTable(
            name: "StatusCoverage",
            columns: table => new
            {
                Id = table.Column<int>(type: "integer", nullable: false),
                CollectionStartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_StatusCoverage", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "StatusExecutions",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                AssignedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                Rig = table.Column<string>(type: "text", nullable: false),
                Model = table.Column<string>(type: "text", nullable: false),
                ModelGroup = table.Column<string>(type: "text", nullable: false),
                Mode = table.Column<string>(type: "text", nullable: false),
                LatencyClass = table.Column<string>(type: "text", nullable: false),
                DispatchedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                FinishedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                QueueSeconds = table.Column<double>(type: "double precision", nullable: true),
                ExecutionSeconds = table.Column<double>(type: "double precision", nullable: true),
                FirstTokenSeconds = table.Column<double>(type: "double precision", nullable: true),
                OutputTokens = table.Column<long>(type: "bigint", nullable: true),
                DecodeTokensPerSecond = table.Column<double>(type: "double precision", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_StatusExecutions", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "StatusLoads",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                ObservedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                Rig = table.Column<string>(type: "text", nullable: false),
                Model = table.Column<string>(type: "text", nullable: false),
                DurationSeconds = table.Column<double>(type: "double precision", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_StatusLoads", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "StatusSlotSamples",
            columns: table => new
            {
                ObservedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                Rig = table.Column<string>(type: "text", nullable: false),
                Capacity = table.Column<int>(type: "integer", nullable: false),
                Busy = table.Column<int>(type: "integer", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_StatusSlotSamples", x => new { x.ObservedAt, x.Rig });
            });

        migrationBuilder.CreateIndex(
            name: "IX_Submissions_Status_Mode_ModelGroup_ExpectedLatency",
            table: "Submissions",
            columns: new[] { "Status", "Mode", "ModelGroup", "ExpectedLatency" });

        migrationBuilder.CreateIndex(
            name: "IX_StatusAdmissions_AcceptedAt",
            table: "StatusAdmissions",
            column: "AcceptedAt");

        migrationBuilder.CreateIndex(
            name: "IX_StatusExecutions_AssignedAt",
            table: "StatusExecutions",
            column: "AssignedAt");

        migrationBuilder.CreateIndex(
            name: "IX_StatusExecutions_ModelGroup_Mode_LatencyClass_DispatchedAt",
            table: "StatusExecutions",
            columns: new[] { "ModelGroup", "Mode", "LatencyClass", "DispatchedAt" });

        migrationBuilder.CreateIndex(
            name: "IX_StatusLoads_ObservedAt",
            table: "StatusLoads",
            column: "ObservedAt");
        migrationBuilder.Sql("""
            INSERT INTO "StatusCoverage" ("Id", "CollectionStartedAt") VALUES (1, clock_timestamp());

            INSERT INTO "StatusAdmissions" ("SubmissionId", "AcceptedAt", "Source", "Outcome")
            SELECT "Id", "AcceptedAt",
                CASE WHEN "SourceSystem" = 'unknown' THEN 'unknown' ELSE 'legacy-' || md5("SourceSystem") END,
                "Status"
            FROM "Submissions";

            CREATE FUNCTION tokueue_status_admission() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF TG_OP = 'INSERT' THEN
                    INSERT INTO "StatusAdmissions" ("SubmissionId", "AcceptedAt", "Source", "Outcome")
                    VALUES (NEW."Id", NEW."AcceptedAt",
                        CASE WHEN NEW."SourceSystem" = 'unknown' THEN 'unknown'
                             ELSE 'legacy-' || md5(NEW."SourceSystem") END, NEW."Status")
                    ON CONFLICT ("SubmissionId") DO NOTHING;
                ELSE
                    UPDATE "StatusAdmissions" SET "Outcome" = NEW."Status" WHERE "SubmissionId" = NEW."Id";
                END IF;
                RETURN NULL;
            END;
            $$;

            CREATE TRIGGER tokueue_status_admission
            AFTER INSERT OR UPDATE OF "Status" ON "Submissions"
            FOR EACH ROW EXECUTE FUNCTION tokueue_status_admission();
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DROP TRIGGER tokueue_status_admission ON "Submissions";
            DROP FUNCTION tokueue_status_admission();
            """);

        migrationBuilder.DropTable(
            name: "StatusAdmissions");

        migrationBuilder.DropTable(
            name: "StatusCoverage");

        migrationBuilder.DropTable(
            name: "StatusExecutions");

        migrationBuilder.DropTable(
            name: "StatusLoads");

        migrationBuilder.DropTable(
            name: "StatusSlotSamples");

        migrationBuilder.DropIndex(
            name: "IX_Submissions_Status_Mode_ModelGroup_ExpectedLatency",
            table: "Submissions");

    }
}

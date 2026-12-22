using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Tokueue.Data.Postgres.Migrations;

/// <inheritdoc />
public partial class _20261221063012_RequestTimings : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "CompletedAt",
            table: "StatusAdmissions",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "DispatchedAt",
            table: "StatusAdmissions",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "DroppedInQueue",
            table: "StatusAdmissions",
            type: "boolean",
            nullable: true);

        migrationBuilder.AddColumn<double>(
            name: "FirstTokenSeconds",
            table: "StatusAdmissions",
            type: "double precision",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "InputBytes",
            table: "StatusAdmissions",
            type: "integer",
            nullable: true);

        migrationBuilder.Sql("""
            CREATE OR REPLACE FUNCTION tokueue_status_admission() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF TG_OP = 'INSERT' THEN
                    INSERT INTO "StatusAdmissions" ("SubmissionId", "AcceptedAt", "Source", "Outcome")
                    VALUES (NEW."Id", NEW."AcceptedAt",
                        CASE WHEN NEW."SourceSystem" = 'unknown' THEN 'unknown'
                             ELSE 'legacy-' || md5(NEW."SourceSystem") END, NEW."Status")
                    ON CONFLICT ("SubmissionId") DO NOTHING;
                ELSE
                    UPDATE "StatusAdmissions" SET "Outcome" = NEW."Status",
                        "CompletedAt" = NEW."CompletedAt", "InputBytes" = NEW."InputBytes",
                        "DroppedInQueue" = CASE WHEN NEW."Status" = 'Abandoned' AND OLD."Status" = 'Queued' THEN TRUE END
                    WHERE "SubmissionId" = NEW."Id";
                END IF;
                RETURN NULL;
            END;
            $$;

            UPDATE "StatusAdmissions" a SET "CompletedAt" = s."CompletedAt", "InputBytes" = s."InputBytes"
            FROM "Submissions" s WHERE s."Id" = a."SubmissionId" AND s."Status" = 'Abandoned';
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE OR REPLACE FUNCTION tokueue_status_admission() RETURNS trigger LANGUAGE plpgsql AS $$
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
            """);
        migrationBuilder.DropColumn(
            name: "CompletedAt",
            table: "StatusAdmissions");

        migrationBuilder.DropColumn(
            name: "DispatchedAt",
            table: "StatusAdmissions");

        migrationBuilder.DropColumn(
            name: "DroppedInQueue",
            table: "StatusAdmissions");

        migrationBuilder.DropColumn(
            name: "FirstTokenSeconds",
            table: "StatusAdmissions");

        migrationBuilder.DropColumn(
            name: "InputBytes",
            table: "StatusAdmissions");
    }
}

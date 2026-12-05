using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Tokueue.Data.Postgres.Migrations;

/// <inheritdoc />
public partial class _20261205153711_SubmissionRecovery : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "InterruptedRetries",
            table: "Submissions",
            type: "integer",
            nullable: false,
            defaultValue: 0);

        migrationBuilder.Sql("""
            UPDATE "Submissions" AS submission
            SET "InterruptedRetries" = history.count
            FROM (
                SELECT "SubmissionId", count(*)::integer AS count
                FROM "DispatchAttempts"
                WHERE "Status" = 'Interrupted'
                GROUP BY "SubmissionId"
            ) AS history
            WHERE submission."Id" = history."SubmissionId" AND submission."Mode" = 'Asynchronous'
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "InterruptedRetries",
            table: "Submissions");
    }
}

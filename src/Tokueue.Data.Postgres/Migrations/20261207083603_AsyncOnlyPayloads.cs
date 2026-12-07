using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Tokueue.Data.Postgres.Migrations;

/// <inheritdoc />
public partial class _20261207083603_AsyncOnlyPayloads : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AlterColumn<string>(
            name: "RequestBody",
            table: "Submissions",
            type: "text",
            nullable: true,
            oldClrType: typeof(string),
            oldType: "text");

        migrationBuilder.Sql("""
            UPDATE "Submissions" SET "RequestBody" = NULL, "Outcome" = NULL, "PromptCacheKey" = NULL
            WHERE "Mode" = 'Synchronous'
            """);

        migrationBuilder.AddCheckConstraint(
            name: "CK_Submissions_PayloadByMode",
            table: "Submissions",
            sql: "(\"Mode\" = 'Synchronous' AND \"RequestBody\" IS NULL AND \"Outcome\" IS NULL AND \"PromptCacheKey\" IS NULL) OR (\"Mode\" = 'Asynchronous' AND \"RequestBody\" IS NOT NULL)");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropCheckConstraint(
            name: "CK_Submissions_PayloadByMode",
            table: "Submissions");

        // Old versions require a non-null body. Content removed by this migration cannot be recovered.
        migrationBuilder.Sql("""
            UPDATE "Submissions" SET "RequestBody" = '{}' WHERE "RequestBody" IS NULL
            """);

        migrationBuilder.AlterColumn<string>(
            name: "RequestBody",
            table: "Submissions",
            type: "text",
            nullable: false,
            oldClrType: typeof(string),
            oldType: "text",
            oldNullable: true);
    }
}

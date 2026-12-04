using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Tokueue.Data.Postgres.Migrations;

/// <inheritdoc />
public partial class _20261204203221_PersistInferenceDemand : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "EstimatedPromptTokens",
            table: "Submissions",
            type: "integer",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "InputBytes",
            table: "Submissions",
            type: "integer",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "RequestedCompletionTokens",
            table: "Submissions",
            type: "integer",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "EstimatedPromptTokens",
            table: "Submissions");

        migrationBuilder.DropColumn(
            name: "InputBytes",
            table: "Submissions");

        migrationBuilder.DropColumn(
            name: "RequestedCompletionTokens",
            table: "Submissions");
    }
}

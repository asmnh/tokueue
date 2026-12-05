using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Tokueue.Data.Postgres.Migrations;

/// <inheritdoc />
public partial class _20261205155342_RetireDispatchAttempts : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "DispatchAttempts");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "DispatchAttempts",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                ExecutingInstanceId = table.Column<Guid>(type: "uuid", nullable: false),
                InferenceDuration = table.Column<TimeSpan>(type: "interval", nullable: true),
                ModelId = table.Column<string>(type: "text", nullable: false),
                NodeId = table.Column<string>(type: "text", nullable: false),
                Outcome = table.Column<string>(type: "jsonb", nullable: true),
                ResponseStatusCode = table.Column<int>(type: "integer", nullable: true),
                StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                Status = table.Column<string>(type: "text", nullable: false),
                SubmissionId = table.Column<Guid>(type: "uuid", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_DispatchAttempts", x => x.Id);
                table.ForeignKey(
                    name: "FK_DispatchAttempts_Submissions_SubmissionId",
                    column: x => x.SubmissionId,
                    principalTable: "Submissions",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_DispatchAttempts_SubmissionId",
            table: "DispatchAttempts",
            column: "SubmissionId");
    }
}

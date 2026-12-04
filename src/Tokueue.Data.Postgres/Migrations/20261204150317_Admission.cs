using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Tokueue.Data.Postgres.Migrations;

/// <inheritdoc />
public partial class _20261204150317_Admission : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "ApiKeys",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Verifier = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                RevokedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ApiKeys", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "DatabaseInitializations",
            columns: table => new
            {
                Id = table.Column<int>(type: "integer", nullable: false),
                InitializedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_DatabaseInitializations", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "RoutingOverrides",
            columns: table => new
            {
                Key = table.Column<string>(type: "text", nullable: false),
                Value = table.Column<string>(type: "text", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_RoutingOverrides", x => x.Key);
            });

        migrationBuilder.CreateTable(
            name: "Submissions",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                RequestId = table.Column<Guid>(type: "uuid", nullable: false),
                AcceptingInstanceId = table.Column<Guid>(type: "uuid", nullable: false),
                ApiKeyId = table.Column<Guid>(type: "uuid", nullable: false),
                Mode = table.Column<string>(type: "text", nullable: false),
                Status = table.Column<string>(type: "text", nullable: false),
                ModelGroup = table.Column<string>(type: "text", nullable: false),
                SpecificModel = table.Column<string>(type: "text", nullable: true),
                ExpectedLatency = table.Column<string>(type: "text", nullable: false),
                OneShot = table.Column<bool>(type: "boolean", nullable: false),
                PromptCacheKey = table.Column<string>(type: "text", nullable: true),
                RequiredCapabilities = table.Column<string[]>(type: "text[]", nullable: false),
                SourceSystem = table.Column<string>(type: "text", nullable: false),
                RequestBody = table.Column<string>(type: "text", nullable: false),
                AcceptedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                NextAttemptAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                Outcome = table.Column<string>(type: "jsonb", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Submissions", x => x.Id);
                table.ForeignKey(
                    name: "FK_Submissions_ApiKeys_ApiKeyId",
                    column: x => x.ApiKeyId,
                    principalTable: "ApiKeys",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "CallbackDeliveries",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                SubmissionId = table.Column<Guid>(type: "uuid", nullable: false),
                Destination = table.Column<string>(type: "text", nullable: false),
                Status = table.Column<string>(type: "text", nullable: false),
                AttemptCount = table.Column<int>(type: "integer", nullable: false),
                NextAttemptAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                LastAttemptAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                LastError = table.Column<string>(type: "text", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_CallbackDeliveries", x => x.Id);
                table.ForeignKey(
                    name: "FK_CallbackDeliveries_Submissions_SubmissionId",
                    column: x => x.SubmissionId,
                    principalTable: "Submissions",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "DispatchAttempts",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                SubmissionId = table.Column<Guid>(type: "uuid", nullable: false),
                ExecutingInstanceId = table.Column<Guid>(type: "uuid", nullable: false),
                NodeId = table.Column<string>(type: "text", nullable: false),
                ModelId = table.Column<string>(type: "text", nullable: false),
                Status = table.Column<string>(type: "text", nullable: false),
                StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                Outcome = table.Column<string>(type: "jsonb", nullable: true)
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
            name: "IX_ApiKeys_Verifier",
            table: "ApiKeys",
            column: "Verifier",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_CallbackDeliveries_Status_NextAttemptAt",
            table: "CallbackDeliveries",
            columns: new[] { "Status", "NextAttemptAt" });

        migrationBuilder.CreateIndex(
            name: "IX_CallbackDeliveries_SubmissionId",
            table: "CallbackDeliveries",
            column: "SubmissionId",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_DispatchAttempts_SubmissionId",
            table: "DispatchAttempts",
            column: "SubmissionId");

        migrationBuilder.CreateIndex(
            name: "IX_Submissions_ApiKeyId",
            table: "Submissions",
            column: "ApiKeyId");

        migrationBuilder.CreateIndex(
            name: "IX_Submissions_Status_NextAttemptAt",
            table: "Submissions",
            columns: new[] { "Status", "NextAttemptAt" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "CallbackDeliveries");

        migrationBuilder.DropTable(
            name: "DatabaseInitializations");

        migrationBuilder.DropTable(
            name: "DispatchAttempts");

        migrationBuilder.DropTable(
            name: "RoutingOverrides");

        migrationBuilder.DropTable(
            name: "Submissions");

        migrationBuilder.DropTable(
            name: "ApiKeys");
    }
}

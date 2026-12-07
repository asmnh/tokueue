using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Tokueue.Data.Postgres.Migrations;

/// <inheritdoc />
public partial class _20261206233532_IndexDispatchUsage : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateIndex(
            name: "IX_StatusExecutions_Rig_DispatchedAt",
            table: "StatusExecutions",
            columns: new[] { "Rig", "DispatchedAt" },
            filter: "\"DispatchedAt\" IS NOT NULL");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_StatusExecutions_Rig_DispatchedAt",
            table: "StatusExecutions");
    }
}

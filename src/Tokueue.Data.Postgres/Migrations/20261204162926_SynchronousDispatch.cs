using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Tokueue.Data.Postgres.Migrations;

/// <inheritdoc />
public partial class _20261204162926_SynchronousDispatch : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<TimeSpan>(
            name: "InferenceDuration",
            table: "DispatchAttempts",
            type: "interval",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "ResponseStatusCode",
            table: "DispatchAttempts",
            type: "integer",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "InferenceDuration",
            table: "DispatchAttempts");

        migrationBuilder.DropColumn(
            name: "ResponseStatusCode",
            table: "DispatchAttempts");
    }
}

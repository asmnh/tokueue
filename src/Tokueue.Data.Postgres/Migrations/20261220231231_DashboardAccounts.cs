using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Tokueue.Data.Postgres.Migrations;

/// <inheritdoc />
public partial class _20261220231231_DashboardAccounts : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>(
            name: "ApiKeyId",
            table: "StatusExecutions",
            type: "uuid",
            nullable: true);

        migrationBuilder.AddColumn<Guid>(
            name: "ApiKeyId",
            table: "StatusAdmissions",
            type: "uuid",
            nullable: true);

        migrationBuilder.AddColumn<byte[]>(
            name: "RejectionBody",
            table: "CallbackDeliveries",
            type: "bytea",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "RejectionContentType",
            table: "CallbackDeliveries",
            type: "text",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "RejectionStatus",
            table: "CallbackDeliveries",
            type: "integer",
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "AllowWithoutVerification",
            table: "ApiKeys",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddColumn<byte[]>(
            name: "EncryptedSecret",
            table: "ApiKeys",
            type: "bytea",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "Name",
            table: "ApiKeys",
            type: "text",
            nullable: false,
            defaultValue: "Bootstrap");

        migrationBuilder.AddColumn<string>(
            name: "RequestValidator",
            table: "ApiKeys",
            type: "text",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "ResponseValidator",
            table: "ApiKeys",
            type: "text",
            nullable: true);

        migrationBuilder.Sql("""
            UPDATE "StatusAdmissions" a SET "ApiKeyId" = s."ApiKeyId"
            FROM "Submissions" s WHERE s."Id" = a."SubmissionId";
            """);

        migrationBuilder.CreateTable(
            name: "Accounts",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Issuer = table.Column<string>(type: "text", nullable: false),
                Subject = table.Column<string>(type: "text", nullable: false),
                GlobalAdmin = table.Column<bool>(type: "boolean", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Accounts", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "AccountKeys",
            columns: table => new
            {
                AccountId = table.Column<Guid>(type: "uuid", nullable: false),
                KeysId = table.Column<Guid>(type: "uuid", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_AccountKeys", x => new { x.AccountId, x.KeysId });
                table.ForeignKey(
                    name: "FK_AccountKeys_Accounts_AccountId",
                    column: x => x.AccountId,
                    principalTable: "Accounts",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_AccountKeys_ApiKeys_KeysId",
                    column: x => x.KeysId,
                    principalTable: "ApiKeys",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_AccountKeys_KeysId",
            table: "AccountKeys",
            column: "KeysId");

        migrationBuilder.CreateIndex(
            name: "IX_Accounts_Issuer_Subject",
            table: "Accounts",
            columns: new[] { "Issuer", "Subject" },
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "AccountKeys");

        migrationBuilder.DropTable(
            name: "Accounts");

        migrationBuilder.DropColumn(
            name: "ApiKeyId",
            table: "StatusExecutions");

        migrationBuilder.DropColumn(
            name: "ApiKeyId",
            table: "StatusAdmissions");

        migrationBuilder.DropColumn(
            name: "RejectionBody",
            table: "CallbackDeliveries");

        migrationBuilder.DropColumn(
            name: "RejectionContentType",
            table: "CallbackDeliveries");

        migrationBuilder.DropColumn(
            name: "RejectionStatus",
            table: "CallbackDeliveries");

        migrationBuilder.DropColumn(
            name: "AllowWithoutVerification",
            table: "ApiKeys");

        migrationBuilder.DropColumn(
            name: "EncryptedSecret",
            table: "ApiKeys");

        migrationBuilder.DropColumn(
            name: "Name",
            table: "ApiKeys");

        migrationBuilder.DropColumn(
            name: "RequestValidator",
            table: "ApiKeys");

        migrationBuilder.DropColumn(
            name: "ResponseValidator",
            table: "ApiKeys");
    }
}

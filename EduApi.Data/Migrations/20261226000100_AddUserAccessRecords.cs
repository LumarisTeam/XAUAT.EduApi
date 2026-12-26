using EduApi.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
namespace EduApi.Data.Migrations;
[DbContext(typeof(EduContext))]
[Migration("20261226000100_AddUserAccessRecords")]
public class AddUserAccessRecords : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE "UserAccessRecords" (
          "Id" text PRIMARY KEY, "Subject" text NOT NULL, "Purpose" text NOT NULL,
          "Name" text NOT NULL, "Scopes" text NOT NULL, "Digest" text NOT NULL,
          "ParentId" text NOT NULL, "Payload" text NOT NULL,
          "CreatedAt" timestamptz NOT NULL, "ExpiresAt" timestamptz NOT NULL,
          "RevokedAt" timestamptz NULL, "LastUsedAt" timestamptz NULL);
        CREATE INDEX "IX_UserAccessRecords_Subject" ON "UserAccessRecords" ("Subject");
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropTable("UserAccessRecords");
}

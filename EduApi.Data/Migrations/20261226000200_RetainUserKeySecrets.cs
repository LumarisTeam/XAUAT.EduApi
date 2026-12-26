using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
namespace EduApi.Data.Migrations;

[DbContext(typeof(EduContext))]
[Migration("20261226000200_RetainUserKeySecrets")]
public class RetainUserKeySecrets : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(name: "ProtectedSecret", table: "UserAccessRecords", type: "text", nullable: false, defaultValue: "");
        // Preserve ciphertext that is still present from the previous replay window.
        // The two supported providers have no common JSON syntax.
        var secret = ActiveProvider == "Microsoft.EntityFrameworkCore.Sqlite"
            ? "json_extract(\"Payload\", '$.Secret')"
            : "\"Payload\"::jsonb ->> 'Secret'";
        migrationBuilder.Sql($"""
            UPDATE "UserAccessRecords"
            SET "ProtectedSecret" = COALESCE({secret}, '')
            WHERE "Purpose" IN ('mcp', 'cal') AND "Payload" <> '';
            """);
    }
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropColumn(name: "ProtectedSecret", table: "UserAccessRecords");
}

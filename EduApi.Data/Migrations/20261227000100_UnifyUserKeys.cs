using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
namespace EduApi.Data.Migrations;

/// The former Purpose column told record types apart. It becomes Kind, and Purpose is
/// now a note written by the user. What a key can read depends only on its scopes.
[DbContext(typeof(EduContext))]
[Migration("20261227000100_UnifyUserKeys")]
public class UnifyUserKeys : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.RenameColumn(name: "Purpose", table: "UserAccessRecords", newName: "Kind");
        migrationBuilder.AddColumn<string>(name: "Purpose", table: "UserAccessRecords", type: "text", nullable: false, defaultValue: "");
        // Keys in the former formats are no longer accepted. They stay visible as revoked.
        // Snapshots held several resources in one row and are rebuilt by the next sync.
        migrationBuilder.Sql("""
            UPDATE "UserAccessRecords"
            SET "Kind" = 'key', "RevokedAt" = COALESCE("RevokedAt", CURRENT_TIMESTAMP)
            WHERE "Kind" IN ('mcp', 'cal');
            DELETE FROM "UserAccessRecords" WHERE "Kind" = 'snapshot';
            """);
    }
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "Purpose", table: "UserAccessRecords");
        migrationBuilder.RenameColumn(name: "Kind", table: "UserAccessRecords", newName: "Purpose");
    }
}

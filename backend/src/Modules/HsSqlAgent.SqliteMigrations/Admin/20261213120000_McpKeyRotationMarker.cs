using Admin.Service.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace HsSqlAgent.SqliteMigrations.Admin;

[DbContext(typeof(AdminContext))]
[Migration("20261213120000_McpKeyRotationMarker")]
public sealed class McpKeyRotationMarker : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.AddColumn<DateTime>(name: "RotatedAt", table: "McpAccessKeys",
            type: "TEXT", nullable: true);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException("Restore the pre-upgrade backup to preserve MCP key rotation state.");
}

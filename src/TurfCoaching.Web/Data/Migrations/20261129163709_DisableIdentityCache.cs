using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TurfCoaching.Web.Data.Migrations
{
    /// <inheritdoc />
    public partial class DisableIdentityCache : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // SQL Server caches identity values and can skip ~1000 numbers after a restart (STU00002 -> STU01002).
            // Turn the cache off so student / coach / invoice / receipt codes stay sequential. Requires SQL Server 2017+
            // and ALTER permission; if either is missing the statement is skipped instead of failing the start-up.
            migrationBuilder.Sql(@"
BEGIN TRY
    EXEC('ALTER DATABASE SCOPED CONFIGURATION SET IDENTITY_CACHE = OFF');
END TRY
BEGIN CATCH
    PRINT 'IDENTITY_CACHE not changed: ' + ERROR_MESSAGE();
END CATCH", suppressTransaction: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
BEGIN TRY
    EXEC('ALTER DATABASE SCOPED CONFIGURATION SET IDENTITY_CACHE = ON');
END TRY
BEGIN CATCH
    PRINT 'IDENTITY_CACHE not changed: ' + ERROR_MESSAGE();
END CATCH", suppressTransaction: true);
        }
    }
}

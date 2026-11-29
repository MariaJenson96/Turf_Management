using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TurfCoaching.Web.Data.Migrations
{
    /// <inheritdoc />
    public partial class TimeSlotTimeRange : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.UpdateData(
                table: "CategoryDetailFields",
                keyColumn: "Id",
                keyValue: 1,
                column: "FieldType",
                value: 5);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.UpdateData(
                table: "CategoryDetailFields",
                keyColumn: "Id",
                keyValue: 1,
                column: "FieldType",
                value: 1);
        }
    }
}

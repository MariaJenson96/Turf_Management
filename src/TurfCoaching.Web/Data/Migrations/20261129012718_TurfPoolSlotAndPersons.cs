using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

#pragma warning disable CA1814 // Prefer jagged arrays over multidimensional

namespace TurfCoaching.Web.Data.Migrations
{
    /// <inheritdoc />
    public partial class TurfPoolSlotAndPersons : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.InsertData(
                table: "CategoryDetailFields",
                columns: new[] { "Id", "ActivityCategoryId", "FieldKey", "FieldType", "IsActive", "IsRequired", "Label", "SortOrder" },
                values: new object[,]
                {
                    { 7, 2, "persons", 2, true, false, "No. of Persons", 4 },
                    { 8, 3, "slot", 5, true, false, "Time Slot", 0 }
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DeleteData(
                table: "CategoryDetailFields",
                keyColumn: "Id",
                keyValue: 7);

            migrationBuilder.DeleteData(
                table: "CategoryDetailFields",
                keyColumn: "Id",
                keyValue: 8);
        }
    }
}

using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Keydral.Storage.Migrations
{
    /// <inheritdoc />
    public partial class ReuseDeletedSecretNames : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Secrets_Name",
                table: "Secrets");

            migrationBuilder.CreateIndex(
                name: "IX_Secrets_Name",
                table: "Secrets",
                column: "Name",
                unique: true,
                filter: "NOT \"IsDeleted\"");

            // Earlier versions did not set DeletedAt. A deleted secret is never changed again, so its last change
            // is the deletion.
            migrationBuilder.Sql(
                """
                UPDATE "Secrets" SET "DeletedAt" = "UpdatedAt" WHERE "IsDeleted" AND "DeletedAt" IS NULL;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Fails, and changes nothing, if a name is used by more than one secret.
            migrationBuilder.DropIndex(
                name: "IX_Secrets_Name",
                table: "Secrets");

            migrationBuilder.CreateIndex(
                name: "IX_Secrets_Name",
                table: "Secrets",
                column: "Name",
                unique: true);
        }
    }
}

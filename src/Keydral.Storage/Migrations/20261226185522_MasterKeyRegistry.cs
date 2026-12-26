using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Keydral.Storage.Migrations
{
    /// <inheritdoc />
    public partial class MasterKeyRegistry : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Keydral has never stored anything in these columns. Encrypted data keys are stored with each secret.
            migrationBuilder.DropColumn(
                name: "EncryptedDataKey",
                table: "EncryptionKeys");

            migrationBuilder.DropColumn(
                name: "InitializationVector",
                table: "EncryptionKeys");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "EncryptedDataKey",
                table: "EncryptionKeys",
                type: "text",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "InitializationVector",
                table: "EncryptionKeys",
                type: "text",
                nullable: true);
        }
    }
}

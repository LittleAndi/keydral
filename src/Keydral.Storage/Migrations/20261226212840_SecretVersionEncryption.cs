using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Keydral.Storage.Migrations
{
    /// <inheritdoc />
    public partial class SecretVersionEncryption : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "AuthenticationTag",
                table: "SecretVersions",
                type: "text",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "EncryptedDataKey",
                table: "SecretVersions",
                type: "text",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "InitializationVector",
                table: "SecretVersions",
                type: "text",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "KeyAuthenticationTag",
                table: "SecretVersions",
                type: "text",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "KeyInitializationVector",
                table: "SecretVersions",
                type: "text",
                nullable: false,
                defaultValue: "");

            // Start the history of existing secrets with their current value. The encrypted value is tied to the
            // secret, its name, its version number and the master key, which are all the same for the copy.
            // Values that cannot be decrypted, because a field or the master key is missing, are left out.
            migrationBuilder.Sql(
                """
                INSERT INTO "SecretVersions" (
                    "Id", "SecretId", "VersionNumber", "EncryptedValue", "EncryptedDataKey", "InitializationVector",
                    "AuthenticationTag", "KeyInitializationVector", "KeyAuthenticationTag", "EncryptionKeyId",
                    "CreatedAt", "CreatedBy")
                SELECT
                    gen_random_uuid(), s."Id", s."CurrentVersion", s."EncryptedValue", s."EncryptedDataKey", s."InitializationVector",
                    s."AuthenticationTag", s."KeyInitializationVector", s."KeyAuthenticationTag", s."EncryptionKeyId",
                    s."UpdatedAt", CASE WHEN s."CurrentVersion" = 1 THEN s."CreatedBy" END
                FROM "Secrets" s
                JOIN "EncryptionKeys" k ON k."Id" = s."EncryptionKeyId"
                WHERE s."EncryptedDataKey" IS NOT NULL
                  AND s."InitializationVector" IS NOT NULL
                  AND s."AuthenticationTag" IS NOT NULL
                  AND s."KeyInitializationVector" IS NOT NULL
                  AND s."KeyAuthenticationTag" IS NOT NULL
                ON CONFLICT DO NOTHING;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Without the columns below, the stored versions can never be decrypted again. The current value of
            // each secret is not affected.
            migrationBuilder.Sql("""DELETE FROM "SecretVersions";""");

            migrationBuilder.DropColumn(
                name: "AuthenticationTag",
                table: "SecretVersions");

            migrationBuilder.DropColumn(
                name: "EncryptedDataKey",
                table: "SecretVersions");

            migrationBuilder.DropColumn(
                name: "InitializationVector",
                table: "SecretVersions");

            migrationBuilder.DropColumn(
                name: "KeyAuthenticationTag",
                table: "SecretVersions");

            migrationBuilder.DropColumn(
                name: "KeyInitializationVector",
                table: "SecretVersions");
        }
    }
}

using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Estranged.Lfs.Registry.Migrations
{
    /// <inheritdoc />
    public partial class AddOciSourceIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "oci_source_layers",
                columns: table => new
                {
                    RepositoryId = table.Column<Guid>(type: "uuid", nullable: false),
                    Digest = table.Column<string>(type: "character varying(71)", maxLength: 71, nullable: false),
                    Os = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    BucketKey = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    EntriesHash = table.Column<string>(type: "character varying(71)", maxLength: 71, nullable: false),
                    Size = table.Column<long>(type: "bigint", nullable: false),
                    MediaType = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    EntriesJson = table.Column<string>(type: "text", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_oci_source_layers", x => new { x.RepositoryId, x.Digest });
                    table.ForeignKey(
                        name: "FK_oci_source_layers_lfs_repositories_RepositoryId",
                        column: x => x.RepositoryId,
                        principalTable: "lfs_repositories",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "oci_source_manifests",
                columns: table => new
                {
                    RepositoryId = table.Column<Guid>(type: "uuid", nullable: false),
                    Tag = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    CommitSha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Os = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Digest = table.Column<string>(type: "character varying(71)", maxLength: 71, nullable: false),
                    ConfigDigest = table.Column<string>(type: "character varying(71)", maxLength: 71, nullable: false),
                    ConfigJson = table.Column<string>(type: "text", nullable: false),
                    ManifestJson = table.Column<string>(type: "text", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_oci_source_manifests", x => new { x.RepositoryId, x.Tag });
                    table.ForeignKey(
                        name: "FK_oci_source_manifests_lfs_repositories_RepositoryId",
                        column: x => x.RepositoryId,
                        principalTable: "lfs_repositories",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_oci_source_layers_RepositoryId_Os_EntriesHash",
                table: "oci_source_layers",
                columns: new[] { "RepositoryId", "Os", "EntriesHash" });

            migrationBuilder.CreateIndex(
                name: "IX_oci_source_manifests_RepositoryId_ConfigDigest",
                table: "oci_source_manifests",
                columns: new[] { "RepositoryId", "ConfigDigest" });

            migrationBuilder.CreateIndex(
                name: "IX_oci_source_manifests_RepositoryId_Digest",
                table: "oci_source_manifests",
                columns: new[] { "RepositoryId", "Digest" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "oci_source_layers");

            migrationBuilder.DropTable(
                name: "oci_source_manifests");
        }
    }
}

using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Estranged.Lfs.Registry.Migrations
{
    /// <summary>Records the tar format each layer was registered in; existing layers are Legacy (0).</summary>
    [DbContext(typeof(RepositoryDbContext))]
    [Migration("20261209120000_AddOciLayerTarFormat")]
    public partial class AddOciLayerTarFormat : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "TarFormat",
                table: "oci_source_layers",
                type: "integer",
                nullable: false,
                defaultValue: 0);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "TarFormat",
                table: "oci_source_layers");
        }
    }
}

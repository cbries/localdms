using Microsoft.EntityFrameworkCore.Migrations;
using NpgsqlTypes;

#nullable disable

namespace Dms.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class OcrConfidenceAwareIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "is_indexed",
                table: "document_pages",
                type: "boolean",
                nullable: false,
                defaultValue: true);

            migrationBuilder.Sql("""
                UPDATE document_pages
                SET is_indexed = false
                WHERE source = 2 AND ocr_confidence IS NOT NULL AND ocr_confidence < 50;
                """);

            migrationBuilder.AlterColumn<NpgsqlTsVector>(
                name: "search_vector",
                table: "document_pages",
                type: "tsvector",
                nullable: true,
                computedColumnSql: "to_tsvector('dms_german'::regconfig, CASE WHEN \"is_indexed\" THEN coalesce(\"text\", '') ELSE '' END)",
                stored: true,
                oldClrType: typeof(NpgsqlTsVector),
                oldType: "tsvector",
                oldNullable: true,
                oldComputedColumnSql: "to_tsvector('dms_german'::regconfig, coalesce(\"text\", ''))",
                oldStored: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "is_indexed",
                table: "document_pages");

            migrationBuilder.AlterColumn<NpgsqlTsVector>(
                name: "search_vector",
                table: "document_pages",
                type: "tsvector",
                nullable: true,
                computedColumnSql: "to_tsvector('dms_german'::regconfig, coalesce(\"text\", ''))",
                stored: true,
                oldClrType: typeof(NpgsqlTsVector),
                oldType: "tsvector",
                oldNullable: true,
                oldComputedColumnSql: "to_tsvector('dms_german'::regconfig, CASE WHEN \"is_indexed\" THEN coalesce(\"text\", '') ELSE '' END)",
                oldStored: true);
        }
    }
}

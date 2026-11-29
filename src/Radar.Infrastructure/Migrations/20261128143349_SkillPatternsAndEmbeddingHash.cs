using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Radar.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class SkillPatternsAndEmbeddingHash : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "pattern",
                table: "skills",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "embedding_hash",
                table: "jobs",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "pattern",
                table: "skills");

            migrationBuilder.DropColumn(
                name: "embedding_hash",
                table: "jobs");
        }
    }
}

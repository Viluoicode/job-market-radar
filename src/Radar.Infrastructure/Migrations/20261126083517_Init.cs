using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;
using NpgsqlTypes;
using Pgvector;

#nullable disable

namespace Radar.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class Init : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterDatabase()
                .Annotation("Npgsql:PostgresExtension:vector", ",,");

            migrationBuilder.CreateTable(
                name: "jobs",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    gold_job_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    source = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    board_token = table.Column<string>(type: "text", nullable: false),
                    title = table.Column<string>(type: "text", nullable: false),
                    company = table.Column<string>(type: "text", nullable: true),
                    location = table.Column<string>(type: "text", nullable: true),
                    is_remote = table.Column<bool>(type: "boolean", nullable: true),
                    role = table.Column<string>(type: "text", nullable: true),
                    level = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    apply_url = table.Column<string>(type: "text", nullable: true),
                    description = table.Column<string>(type: "text", nullable: true),
                    salary_min = table.Column<decimal>(type: "numeric", nullable: true),
                    salary_max = table.Column<decimal>(type: "numeric", nullable: true),
                    salary_currency = table.Column<string>(type: "character varying(3)", maxLength: 3, nullable: true),
                    salary_interval = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: true),
                    salary_range_plausible = table.Column<bool>(type: "boolean", nullable: true),
                    posted_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    first_seen_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    last_seen_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    last_snapshot_date = table.Column<DateOnly>(type: "date", nullable: false),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    embedding = table.Column<Vector>(type: "vector(1024)", nullable: true),
                    search_vector = table.Column<NpgsqlTsVector>(type: "tsvector", nullable: true, computedColumnSql: "setweight(to_tsvector('english', coalesce(title, '')), 'A') || setweight(to_tsvector('english', coalesce(company, '')), 'B') || setweight(to_tsvector('english', coalesce(description, '')), 'C')", stored: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_jobs", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "load_runs",
                columns: table => new
                {
                    pipeline_run_id = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    snapshot_date = table.Column<DateOnly>(type: "date", nullable: false),
                    fact_snapshot_id = table.Column<string>(type: "text", nullable: false),
                    jobs_inserted = table.Column<int>(type: "integer", nullable: false),
                    jobs_updated = table.Column<int>(type: "integer", nullable: false),
                    jobs_unchanged = table.Column<int>(type: "integer", nullable: false),
                    jobs_deactivated = table.Column<int>(type: "integer", nullable: false),
                    trend_rows = table.Column<int>(type: "integer", nullable: false),
                    loaded_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_load_runs", x => x.pipeline_run_id);
                });

            migrationBuilder.CreateTable(
                name: "role_demands",
                columns: table => new
                {
                    snapshot_date = table.Column<DateOnly>(type: "date", nullable: false),
                    role = table.Column<string>(type: "text", nullable: false),
                    job_count = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_role_demands", x => new { x.snapshot_date, x.role });
                });

            migrationBuilder.CreateTable(
                name: "skills",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    name = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    category = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_skills", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "job_skills",
                columns: table => new
                {
                    job_id = table.Column<long>(type: "bigint", nullable: false),
                    skill_id = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_job_skills", x => new { x.job_id, x.skill_id });
                    table.ForeignKey(
                        name: "fk_job_skills_jobs_job_id",
                        column: x => x.job_id,
                        principalTable: "jobs",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_job_skills_skills_skill_id",
                        column: x => x.skill_id,
                        principalTable: "skills",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "trend_snapshots",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    snapshot_date = table.Column<DateOnly>(type: "date", nullable: false),
                    role = table.Column<string>(type: "text", nullable: true),
                    skill_id = table.Column<int>(type: "integer", nullable: false),
                    skill_rank = table.Column<int>(type: "integer", nullable: false),
                    job_count = table.Column<int>(type: "integer", nullable: false),
                    company_count = table.Column<int>(type: "integer", nullable: false),
                    posting_total = table.Column<int>(type: "integer", nullable: false),
                    share_pct = table.Column<decimal>(type: "numeric(5,1)", precision: 5, scale: 1, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_trend_snapshots", x => x.id);
                    table.ForeignKey(
                        name: "fk_trend_snapshots_skills_skill_id",
                        column: x => x.skill_id,
                        principalTable: "skills",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_job_skills_skill_id",
                table: "job_skills",
                column: "skill_id");

            migrationBuilder.CreateIndex(
                name: "ix_jobs_embedding",
                table: "jobs",
                column: "embedding")
                .Annotation("Npgsql:IndexMethod", "hnsw")
                .Annotation("Npgsql:IndexOperators", new[] { "vector_cosine_ops" });

            migrationBuilder.CreateIndex(
                name: "ix_jobs_gold_job_id",
                table: "jobs",
                column: "gold_job_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_jobs_is_active_role",
                table: "jobs",
                columns: new[] { "is_active", "role" });

            migrationBuilder.CreateIndex(
                name: "ix_jobs_posted_at",
                table: "jobs",
                column: "posted_at");

            migrationBuilder.CreateIndex(
                name: "ix_jobs_search_vector",
                table: "jobs",
                column: "search_vector")
                .Annotation("Npgsql:IndexMethod", "GIN");

            migrationBuilder.CreateIndex(
                name: "ix_skills_name",
                table: "skills",
                column: "name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_trend_snapshots_skill_id",
                table: "trend_snapshots",
                column: "skill_id");

            migrationBuilder.CreateIndex(
                name: "ix_trend_snapshots_snapshot_date_role_skill_id",
                table: "trend_snapshots",
                columns: new[] { "snapshot_date", "role", "skill_id" },
                unique: true)
                .Annotation("Npgsql:NullsDistinct", false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "job_skills");

            migrationBuilder.DropTable(
                name: "load_runs");

            migrationBuilder.DropTable(
                name: "role_demands");

            migrationBuilder.DropTable(
                name: "trend_snapshots");

            migrationBuilder.DropTable(
                name: "jobs");

            migrationBuilder.DropTable(
                name: "skills");
        }
    }
}

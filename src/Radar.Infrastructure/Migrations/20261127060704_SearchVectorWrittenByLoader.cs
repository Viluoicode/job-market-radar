using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Radar.Infrastructure.Migrations
{
    /// <summary>
    /// <c>search_vector</c> stops being a stored generated column and becomes a plain column the Loader
    /// writes only when a posting's text changes. <c>DROP EXPRESSION</c> keeps the existing values and the
    /// GIN index, so nothing is recomputed. Written by hand: EF would drop and re-add the column.
    /// </summary>
    public partial class SearchVectorWrittenByLoader : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("ALTER TABLE jobs ALTER COLUMN search_vector DROP EXPRESSION;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP INDEX IF EXISTS ix_jobs_search_vector;
                ALTER TABLE jobs DROP COLUMN search_vector;
                ALTER TABLE jobs ADD COLUMN search_vector tsvector GENERATED ALWAYS AS (
                  setweight(to_tsvector('english', coalesce(title, '')), 'A') ||
                  setweight(to_tsvector('english', coalesce(company, '')), 'B') ||
                  setweight(to_tsvector('english', coalesce(description, '')), 'C')) STORED;
                CREATE INDEX ix_jobs_search_vector ON jobs USING GIN (search_vector);
                """);
        }
    }
}

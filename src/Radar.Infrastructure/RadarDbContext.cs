using Microsoft.EntityFrameworkCore;
using NpgsqlTypes;
using Radar.Domain;

namespace Radar.Infrastructure;

public class RadarDbContext(DbContextOptions<RadarDbContext> options) : DbContext(options)
{
    public const int EmbeddingDimensions = 1024;   // Bedrock Titan Text Embeddings v2
    public const string SearchVector = "SearchVector";

    public DbSet<Job> Jobs => Set<Job>();
    public DbSet<Skill> Skills => Set<Skill>();
    public DbSet<JobSkill> JobSkills => Set<JobSkill>();
    public DbSet<TrendSnapshot> TrendSnapshots => Set<TrendSnapshot>();
    public DbSet<RoleDemand> RoleDemands => Set<RoleDemand>();
    public DbSet<LoadRun> LoadRuns => Set<LoadRun>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.HasPostgresExtension("vector");

        b.Entity<Job>(e =>
        {
            e.HasIndex(j => j.GoldJobId).IsUnique();   // reloads update, never duplicate
            e.Property(j => j.GoldJobId).HasMaxLength(64);
            e.Property(j => j.Source).HasMaxLength(32);
            e.Property(j => j.SalaryCurrency).HasMaxLength(3);
            e.Property(j => j.SalaryInterval).HasMaxLength(8);
            e.Property(j => j.Level).HasConversion<string>().HasMaxLength(16);
            e.Property(j => j.Embedding).HasColumnType($"vector({EmbeddingDimensions})");
            // Full-text search: title weighs most, then company, then description.
            e.Property<NpgsqlTsVector>(SearchVector)
                .HasComputedColumnSql(
                    "setweight(to_tsvector('english', coalesce(title, '')), 'A') || " +
                    "setweight(to_tsvector('english', coalesce(company, '')), 'B') || " +
                    "setweight(to_tsvector('english', coalesce(description, '')), 'C')", stored: true);
            e.HasIndex(SearchVector).HasMethod("GIN");
            e.HasIndex(j => j.Embedding).HasMethod("hnsw").HasOperators("vector_cosine_ops");
            e.HasIndex(j => j.PostedAt);
            e.HasIndex(j => new { j.IsActive, j.Role });
        });

        b.Entity<Skill>(e =>
        {
            e.HasIndex(s => s.Name).IsUnique();
            e.Property(s => s.Name).HasMaxLength(64);
            e.Property(s => s.Category).HasMaxLength(16);
        });

        b.Entity<JobSkill>(e =>
        {
            e.HasKey(js => new { js.JobId, js.SkillId });
            e.HasIndex(js => js.SkillId);
        });

        b.Entity<TrendSnapshot>(e =>
        {
            // Role NULL is the all-postings scope; NULLS NOT DISTINCT keeps it unique per day and skill.
            e.HasIndex(t => new { t.SnapshotDate, t.Role, t.SkillId }).IsUnique().AreNullsDistinct(false);
            e.Property(t => t.SharePct).HasPrecision(5, 1);
        });

        b.Entity<RoleDemand>(e => e.HasKey(r => new { r.SnapshotDate, r.Role }));

        b.Entity<LoadRun>(e =>
        {
            e.HasKey(l => l.PipelineRunId);
            e.Property(l => l.PipelineRunId).HasMaxLength(80);
        });
    }
}

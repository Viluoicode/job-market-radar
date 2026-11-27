using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Radar.Infrastructure;
using Radar.Loader;

namespace Radar.Tests;

[Collection(PostgresCollection.Name)]
public class LoaderTests(PostgresFixture postgres)
{
    private static readonly DateOnly Day1 = new(2026, 11, 26);
    private static readonly DateOnly Day2 = new(2026, 11, 27);

    private static GoldSnapshot First() => Gold.Snapshot("run-1", Day1,
        Gold.Job("a", "Senior Data Engineer", "Data Engineer", ["Python", "SQL", "Spark"], salaryMin: 150000, salaryMax: 190000),
        Gold.Job("b", "Data Engineer", "Data Engineer", ["Python", "Airflow"]),
        Gold.Job("c", "Backend Engineer", "Backend Engineer", ["Go", "PostgreSQL"]));

    private static async Task<LoadResult> Load(string connection, GoldSnapshot snapshot, bool force = false)
    {
        await using var db = new RadarDbContext(Database.Options(connection));
        return await new PostgresLoader(db, NullLogger<PostgresLoader>.Instance).LoadAsync(snapshot, force, default);
    }

    [DockerFact]
    public async Task Loading_the_same_run_again_changes_nothing()
    {
        var connection = await postgres.NewDatabaseAsync();
        var first = await Load(connection, First());
        Assert.Equal((3, 0, 0), (first.Inserted, first.Updated, first.Unchanged));
        Assert.Equal(7, first.JobSkills);

        var again = await Load(connection, First());
        Assert.True(again.Skipped);                                     // the run is recorded as loaded

        var forced = await Load(connection, First(), force: true);
        Assert.Equal((0, 0, 3), (forced.Inserted, forced.Updated, forced.Unchanged));   // identical rows untouched

        await using var db = new RadarDbContext(Database.Options(connection));
        Assert.Equal(3, await db.Jobs.CountAsync());
        Assert.Equal(7, await db.JobSkills.CountAsync());
        Assert.Equal(1, await db.LoadRuns.CountAsync());
        Assert.Equal(await db.TrendSnapshots.CountAsync(), First().SkillDemand.Count);
    }

    [DockerFact]
    public async Task The_next_day_updates_deactivates_and_resets_changed_embeddings()
    {
        var connection = await postgres.NewDatabaseAsync();
        await Load(connection, First());
        await using (var db = new RadarDbContext(Database.Options(connection)))
            await db.Database.ExecuteSqlRawAsync(
                $"UPDATE jobs SET embedding = array_fill(0.1, ARRAY[{RadarDbContext.EmbeddingDimensions}])::vector");

        var next = Gold.Snapshot("run-2", Day2,
            Gold.Job("a", "Senior Data Engineer", "Data Engineer", ["Python", "SQL", "Spark"], salaryMin: 150000,
                     salaryMax: 190000, seen: Day2),
            Gold.Job("b", "Data Engineer", "Data Engineer", ["Python", "Airflow", "dbt"], "edited text", seen: Day2),
            Gold.Job("d", "ML Engineer", "ML / AI Engineer", ["Python", "PyTorch"], seen: Day2));
        var result = await Load(connection, next);
        // "a" was only seen again: not an update. "b" changed its text and skills.
        Assert.Equal((1, 1, 1, 1), (result.Inserted, result.Updated, result.Unchanged, result.Deactivated));

        await using var check = new RadarDbContext(Database.Options(connection));
        var jobs = await check.Jobs.Include(j => j.Skills).ThenInclude(s => s.Skill).ToDictionaryAsync(j => j.GoldJobId);
        Assert.False(jobs["c"].IsActive);                               // gone from the board: kept, inactive
        Assert.Equal(Day2, jobs["a"].LastSnapshotDate);                 // seen again today
        Assert.Equal(Day2, DateOnly.FromDateTime(jobs["a"].LastSeenAt.UtcDateTime));
        Assert.NotNull(jobs["a"].Embedding);                            // same text: embedding kept
        Assert.Null(jobs["b"].Embedding);                               // new text: embed again
        Assert.Equal(["Airflow", "Python", "dbt"], jobs["b"].Skills.Select(s => s.Skill.Name).Order(StringComparer.Ordinal));
        Assert.Equal(2, await check.TrendSnapshots.Select(t => t.SnapshotDate).Distinct().CountAsync());

        // The search vector follows the text: the new words of "b" are found, the new posting "d" too.
        var found = await check.Database.SqlQuery<string>($"""
            SELECT gold_job_id AS "Value" FROM jobs
            WHERE search_vector @@ websearch_to_tsquery('english', 'edited') OR search_vector @@ websearch_to_tsquery('english', 'ML')
            ORDER BY 1
            """).ToListAsync();
        Assert.Equal(["b", "d"], found);
    }

    [DockerFact]
    public async Task The_api_role_can_read_everything_and_write_nothing()
    {
        var connection = await postgres.NewDatabaseAsync();
        await Load(connection, First());
        await using (var db = new RadarDbContext(Database.Options(connection)))
        {
            await DatabaseRoles.EnsureAsync(db, default);
            await DatabaseRoles.EnsureAsync(db, default);                // idempotent
            // Tests sign in with a password; on RDS the role has none and uses an IAM token.
            await db.Database.ExecuteSqlRawAsync($"ALTER ROLE {Database.ApiRole} PASSWORD 'test-only'");
        }

        var api = new Npgsql.NpgsqlConnectionStringBuilder(connection)
            { Username = Database.ApiRole, Password = "test-only" }.ToString();
        await using var asApi = new RadarDbContext(Database.Options(api));
        Assert.Equal(3, await asApi.Jobs.CountAsync());
        Assert.Equal(7, await asApi.JobSkills.CountAsync());
        var denied = await Assert.ThrowsAsync<Npgsql.PostgresException>(() =>
            asApi.Database.ExecuteSqlRawAsync("UPDATE jobs SET title = 'x'"));
        Assert.Equal("42501", denied.SqlState);                         // insufficient_privilege
        await Assert.ThrowsAsync<Npgsql.PostgresException>(() =>
            asApi.Database.ExecuteSqlRawAsync("CREATE TABLE sneaky (id int)"));
    }

    [DockerFact]
    public async Task An_older_snapshot_never_overwrites_a_newer_one()
    {
        var connection = await postgres.NewDatabaseAsync();
        await Load(connection, Gold.Snapshot("run-2", Day2, Gold.Job("a", "Data Engineer", "Data Engineer", ["SQL"])));
        var stale = await Load(connection, Gold.Snapshot("run-1", Day1, Gold.Job("a", "Old title", "Data Engineer", ["SQL"])));
        Assert.True(stale.Skipped);
        Assert.Contains("older", stale.Reason);
    }
}

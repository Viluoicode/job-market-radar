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

    /// <summary>What the export step would produce: a vector for every posting's embedding text.</summary>
    private static EmbeddingSet Embed(GoldSnapshot snapshot) => new("fake", snapshot.Jobs.Select(EmbeddingText.For)
        .DistinctBy(EmbeddingText.Hash).ToDictionary(EmbeddingText.Hash, FakeEmbeddingClient.Vector));

    private static async Task<LoadResult> Load(string connection, GoldSnapshot snapshot, EmbeddingSet embeddings)
    {
        await using var db = new RadarDbContext(Database.Options(connection));
        return await new PostgresLoader(db, NullLogger<PostgresLoader>.Instance).LoadAsync(snapshot, embeddings, false, default);
    }

    [DockerFact]
    public async Task The_next_day_updates_deactivates_and_embeds_only_changed_text()
    {
        var connection = await postgres.NewDatabaseAsync();
        var first = await Load(connection, First(), Embed(First()));
        Assert.Equal(3, first.Embeddings);
        string? hashOfA;
        await using (var db = new RadarDbContext(Database.Options(connection)))
            hashOfA = await db.Jobs.Where(j => j.GoldJobId == "a").Select(j => j.EmbeddingHash).SingleAsync();

        var next = Gold.Snapshot("run-2", Day2,
            Gold.Job("a", "Senior Data Engineer", "Data Engineer", ["Python", "SQL", "Spark"], salaryMin: 150000,
                     salaryMax: 190000, seen: Day2),
            Gold.Job("b", "Data Engineer", "Data Engineer", ["Python", "Airflow", "dbt"], "edited text", seen: Day2),
            Gold.Job("d", "ML Engineer", "ML / AI Engineer", ["Python", "PyTorch"], seen: Day2));
        var result = await Load(connection, next, Embed(next));
        // "a" was only seen again: not an update. "b" changed its text and skills.
        Assert.Equal((1, 1, 1, 1), (result.Inserted, result.Updated, result.Unchanged, result.Deactivated));
        Assert.Equal(2, result.Embeddings);                             // "b" (new text) and "d" (new posting)
        var same = await Load(connection, next, Embed(next));
        Assert.Equal((true, 0), (same.Skipped, same.Embeddings));       // loaded, and every vector is there

        await using var check = new RadarDbContext(Database.Options(connection));
        var jobs = await check.Jobs.Include(j => j.Skills).ThenInclude(s => s.Skill).ToDictionaryAsync(j => j.GoldJobId);
        Assert.False(jobs["c"].IsActive);                               // gone from the board: kept, inactive
        Assert.Equal(Day2, jobs["a"].LastSnapshotDate);                 // seen again today
        Assert.Equal(Day2, DateOnly.FromDateTime(jobs["a"].LastSeenAt.UtcDateTime));
        Assert.Equal(hashOfA, jobs["a"].EmbeddingHash);                 // same text: vector kept
        Assert.Equal(EmbeddingText.Hash(EmbeddingText.For(next.Jobs[1])), jobs["b"].EmbeddingHash);
        Assert.Equal(FakeEmbeddingClient.Vector(EmbeddingText.For(next.Jobs[1])), jobs["b"].Embedding!.ToArray());
        Assert.Equal(["Airflow", "Python", "dbt"], jobs["b"].Skills.Select(s => s.Skill.Name).Order(StringComparer.Ordinal));
        // The dictionary's regexes are stored with the skills, for matching CVs.
        Assert.Equal(83, await check.Skills.CountAsync(s => s.Pattern != null));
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
    public async Task A_second_run_on_the_same_day_closes_what_it_no_longer_lists()
    {
        var connection = await postgres.NewDatabaseAsync();
        await Load(connection, First());

        // 30 Nov 2026 had two runs: 413 postings the second no longer listed stayed open.
        var second = Gold.Snapshot("run-1b", Day1,
            Gold.Job("a", "Senior Data Engineer", "Data Engineer", ["Python", "SQL", "Spark"], salaryMin: 150000, salaryMax: 190000),
            Gold.Job("d", "ML Engineer", "ML / AI Engineer", ["Python", "PyTorch"]));
        var result = await Load(connection, second);
        Assert.Equal((1, 0, 1, 2), (result.Inserted, result.Updated, result.Unchanged, result.Deactivated));
        await using (var db = new RadarDbContext(Database.Options(connection)))
            Assert.Equal(["a", "d"], await db.Jobs.Where(j => j.IsActive).Select(j => j.GoldJobId).Order().ToListAsync());

        // Listed again: open again. Forcing an older day closes nothing a newer day has seen.
        await Load(connection, Gold.Snapshot("run-2", Day2,
            Gold.Job("a", "Senior Data Engineer", "Data Engineer", ["Python"], seen: Day2),
            Gold.Job("b", "Data Engineer", "Data Engineer", ["Python"], seen: Day2)));
        var older = await Load(connection, Gold.Snapshot("run-0", Day1,
            Gold.Job("a", "Senior Data Engineer", "Data Engineer", ["Python"])), force: true);
        Assert.Equal(0, older.Deactivated);
        await using var check = new RadarDbContext(Database.Options(connection));
        Assert.Equal(["a", "b"], await check.Jobs.Where(j => j.IsActive).Select(j => j.GoldJobId).Order().ToListAsync());
    }

    [DockerFact]
    public async Task Vectors_missing_from_the_first_export_of_a_run_are_completed_by_the_next()
    {
        var connection = await postgres.NewDatabaseAsync();
        var all = Embed(First());
        var partial = new EmbeddingSet(all.Model, all.Vectors.Take(1).ToDictionary());
        Assert.Equal(1, (await Load(connection, First(), partial)).Embeddings);

        var second = await Load(connection, First(), all);              // same run, already loaded
        Assert.Equal((true, 2), (second.Skipped, second.Embeddings));
        await using var db = new RadarDbContext(Database.Options(connection));
        Assert.Equal(3, await db.Jobs.CountAsync(j => j.Embedding != null));

        // A run that is no longer the latest writes nothing.
        await Load(connection, Gold.Snapshot("run-2", Day2, Gold.Job("a", "Data Engineer", "Data Engineer", ["SQL"])));
        var old = await Load(connection, First(), all);
        Assert.Equal((true, 0), (old.Skipped, old.Embeddings));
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

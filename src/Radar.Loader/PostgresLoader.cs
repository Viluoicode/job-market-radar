using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using Radar.Domain;
using Radar.Infrastructure;

namespace Radar.Loader;

public sealed record LoadResult(bool Skipped, string Reason, int Inserted, int Updated, int Unchanged, int Deactivated,
    int JobSkills, int TrendRows, int RoleRows, int Embeddings = 0);

/// <summary>
/// Writes one Gold snapshot to Postgres in a single transaction, idempotently:
/// <list type="bullet">
/// <item>a pipeline run already loaded is skipped (unless forced);</item>
/// <item>jobs are upserted on <c>gold_job_id</c>, so reloading the same run changes nothing;</item>
/// <item>jobs absent from the snapshot become inactive (history is kept, not deleted);</item>
/// <item>trend and role rows are replaced for every day the snapshot carries.</item>
/// </list>
/// </summary>
public sealed class PostgresLoader(RadarDbContext db, ILogger<PostgresLoader> log)
{
    /// <summary>Why this publication needs no load, or null when it should be loaded. Cheap: the Loader
    /// asks before it runs any Athena query.</summary>
    public async Task<string?> SkipReasonAsync(GoldPublication p, bool force, CancellationToken ct)
    {
        if (force) return null;
        if (await db.LoadRuns.AnyAsync(r => r.PipelineRunId == p.RunId, ct))
            return $"run {p.RunId} is already loaded";
        var newest = await db.LoadRuns.MaxAsync(r => (DateOnly?)r.SnapshotDate, ct);
        return newest > p.SnapshotDate ? $"snapshot {p.SnapshotDate} is older than the loaded {newest}" : null;
    }

    public Task<LoadResult> LoadAsync(GoldSnapshot gold, bool force, CancellationToken ct) =>
        LoadAsync(gold, null, force, ct);

    /// <param name="embeddings">Vectors by <see cref="EmbeddingText.Hash"/>; a posting gets a new vector only
    /// when its hash differs from the stored one. Null leaves every vector as it is.</param>
    public async Task<LoadResult> LoadAsync(GoldSnapshot gold, EmbeddingSet? embeddings, bool force, CancellationToken ct)
    {
        var p = gold.Publication;
        if (await SkipReasonAsync(p, force, ct) is { } reason)
            return new LoadResult(true, reason, 0, 0, 0, 0, 0, 0, 0, await CompleteEmbeddingsAsync(gold, embeddings, ct));

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var conn = (NpgsqlConnection)db.Database.GetDbConnection();

        await UpsertSkillsAsync(conn, gold, ct);
        await CopyJobsAsync(conn, gold.Jobs, ct);
        var (inserted, updated) = await UpsertJobsAsync(conn, p.SnapshotDate, ct);
        // Absent from this snapshot, not merely last seen before its day: a day can have more than one run, and
        // 413 postings the second run of 30 Nov 2026 no longer listed stayed open. Forcing an older day leaves
        // what a newer day has seen.
        var deactivated = await ExecAsync(conn, """
            UPDATE jobs j SET is_active = false
            WHERE j.is_active AND j.last_snapshot_date <= @day
              AND NOT EXISTS (SELECT 1 FROM stage_jobs s WHERE s.gold_job_id = j.gold_job_id)
            """, ct, ("day", p.SnapshotDate));
        var jobSkills = await ReplaceJobSkillsAsync(conn, ct);
        var trendRows = await ReplaceTrendsAsync(conn, gold.SkillDemand, ct);
        var roleRows = await ReplaceRoleDemandAsync(conn, gold.RoleDemand, ct);
        var vectors = embeddings is null ? 0 : await WriteEmbeddingsAsync(conn, gold.Jobs, embeddings, ct);

        var result = new LoadResult(false, "loaded", inserted, updated, gold.Jobs.Count - inserted - updated,
            deactivated, jobSkills, trendRows, roleRows, vectors);
        await ExecAsync(conn, """
            INSERT INTO load_runs (pipeline_run_id, snapshot_date, fact_snapshot_id, jobs_inserted, jobs_updated,
                                   jobs_unchanged, jobs_deactivated, trend_rows, loaded_at)
            VALUES (@run, @day, @fact, @ins, @upd, @same, @off, @trends, now())
            ON CONFLICT (pipeline_run_id) DO UPDATE SET loaded_at = now(), jobs_inserted = excluded.jobs_inserted,
                jobs_updated = excluded.jobs_updated, jobs_unchanged = excluded.jobs_unchanged,
                jobs_deactivated = excluded.jobs_deactivated, trend_rows = excluded.trend_rows
            """, ct, ("run", p.RunId), ("day", p.SnapshotDate), ("fact", p.Version("fact_job_posting")),
            ("ins", result.Inserted), ("upd", result.Updated), ("same", result.Unchanged),
            ("off", result.Deactivated), ("trends", result.TrendRows));
        await tx.CommitAsync(ct);
        log.LogInformation("Loaded {Run}: {Result}", p.RunId, result);
        return result;
    }

    /// <summary>Every skill the run names, with its category and, from the dictionary, its regex. A skill that
    /// leaves the dictionary keeps its row (old postings and trends refer to it) but loses its pattern, so CVs
    /// are no longer matched against it.</summary>
    private static async Task UpsertSkillsAsync(NpgsqlConnection conn, GoldSnapshot gold, CancellationToken ct)
    {
        var skills = gold.Dictionary.ToDictionary(d => d.Skill, d => (d.Category, (string?)d.Pattern));
        foreach (var s in gold.SkillDemand)
            skills.TryAdd(s.Skill, (s.Category, null));
        foreach (var name in gold.Jobs.SelectMany(j => j.Skills))
            skills.TryAdd(name, ("other", null));
        await ExecAsync(conn, """
            INSERT INTO skills (name, category, pattern) SELECT * FROM unnest(@names, @cats, @patterns)
            ON CONFLICT (name) DO UPDATE SET category = excluded.category, pattern = excluded.pattern
              WHERE (skills.category, skills.pattern) IS DISTINCT FROM (excluded.category, excluded.pattern)
            """, ct, ("names", skills.Keys.ToArray()), ("cats", skills.Values.Select(v => v.Category).ToArray()),
            ("patterns", skills.Values.Select(v => v.Item2).ToArray()));
    }

    /// <summary>The same run exported again with more vectors (an export may stop at its time budget): write
    /// those, and nothing else. An older run writes nothing.</summary>
    private async Task<int> CompleteEmbeddingsAsync(GoldSnapshot gold, EmbeddingSet? embeddings, CancellationToken ct)
    {
        if (embeddings is null) return 0;
        var latest = await db.LoadRuns.OrderByDescending(r => r.LoadedAt).Select(r => r.PipelineRunId)
            .FirstOrDefaultAsync(ct);
        if (latest != gold.Publication.RunId) return 0;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var written = await WriteEmbeddingsAsync((NpgsqlConnection)db.Database.GetDbConnection(), gold.Jobs,
            embeddings, ct);
        await tx.CommitAsync(ct);
        return written;
    }

    /// <summary>
    /// Store the vector of every posting whose embedding text changed (hash differs) and whose new vector the
    /// file has. Unchanged postings are not staged at all: on a normal night that is nearly all of them.
    /// </summary>
    private static async Task<int> WriteEmbeddingsAsync(NpgsqlConnection conn, IReadOnlyList<GoldJob> jobs,
        EmbeddingSet embeddings, CancellationToken ct)
    {
        var stored = new Dictionary<string, string?>();
        await using (var cmd = new NpgsqlCommand(
                         "SELECT gold_job_id, embedding_hash FROM jobs WHERE gold_job_id = ANY(@ids)", conn))
        {
            cmd.Parameters.AddWithValue("ids", jobs.Select(j => j.GoldJobId).ToArray());
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                stored[reader.GetString(0)] = reader.IsDBNull(1) ? null : reader.GetString(1);
        }

        var changed = jobs.Select(j => (Job: j, Hash: EmbeddingText.Hash(EmbeddingText.For(j))))
            .Where(x => stored.GetValueOrDefault(x.Job.GoldJobId) != x.Hash && embeddings.Vectors.ContainsKey(x.Hash))
            .ToList();
        if (changed.Count == 0) return 0;

        await ExecAsync(conn, $"""
            CREATE TEMP TABLE stage_embeddings (gold_job_id text, hash text,
              embedding vector({RadarDbContext.EmbeddingDimensions})) ON COMMIT DROP
            """, ct);
        // Inserting into the HNSW index is the slow part (9,047 vectors: 95 s on a 2-CPU, 1 GB Postgres, measured
        // 29 Nov 2026), so the update runs in batches that each stay well inside the command timeout.
        var written = 0;
        foreach (var batch in changed.Chunk(EmbeddingBatch))
        {
            await ExecAsync(conn, "TRUNCATE stage_embeddings", ct);
            await using (var copy = await conn.BeginBinaryImportAsync("COPY stage_embeddings FROM STDIN (FORMAT BINARY)", ct))
            {
                foreach (var (job, hash) in batch)
                {
                    await copy.StartRowAsync(ct);
                    await copy.WriteAsync(job.GoldJobId, NpgsqlDbType.Text, ct);
                    await copy.WriteAsync(hash, NpgsqlDbType.Text, ct);
                    await copy.WriteAsync(new Pgvector.Vector(embeddings.Vectors[hash]), "vector", ct);
                }
                await copy.CompleteAsync(ct);
            }
            written += await ExecAsync(conn, """
                UPDATE jobs j SET embedding = s.embedding, embedding_hash = s.hash
                FROM stage_embeddings s WHERE j.gold_job_id = s.gold_job_id
                """, ct);
        }
        return written;
    }

    private const int EmbeddingBatch = 1000;

    private static async Task CopyJobsAsync(NpgsqlConnection conn, IReadOnlyList<GoldJob> jobs, CancellationToken ct)
    {
        await ExecAsync(conn, """
            CREATE TEMP TABLE stage_jobs (
              gold_job_id text, source text, board_token text, title text, company text, location text,
              is_remote boolean, role text, level text, apply_url text, description text,
              salary_min numeric, salary_max numeric, salary_currency text, salary_interval text,
              salary_range_plausible boolean, posted_at timestamptz, first_seen_at timestamptz,
              last_seen_at timestamptz, skills text[]) ON COMMIT DROP
            """, ct);
        await using var copy = await conn.BeginBinaryImportAsync(
            "COPY stage_jobs FROM STDIN (FORMAT BINARY)", ct);
        foreach (var j in jobs)
        {
            await copy.StartRowAsync(ct);
            await copy.WriteAsync(j.GoldJobId, NpgsqlDbType.Text, ct);
            await copy.WriteAsync(j.Source, NpgsqlDbType.Text, ct);
            await copy.WriteAsync(j.BoardToken, NpgsqlDbType.Text, ct);
            await copy.WriteAsync(j.Title, NpgsqlDbType.Text, ct);
            await WriteNullableAsync(copy, j.Company, NpgsqlDbType.Text, ct);
            await WriteNullableAsync(copy, j.Location, NpgsqlDbType.Text, ct);
            await WriteNullableAsync(copy, j.IsRemote, NpgsqlDbType.Boolean, ct);
            await WriteNullableAsync(copy, j.Role, NpgsqlDbType.Text, ct);
            await copy.WriteAsync(j.Level.ToString(), NpgsqlDbType.Text, ct);
            await WriteNullableAsync(copy, j.ApplyUrl, NpgsqlDbType.Text, ct);
            await WriteNullableAsync(copy, j.Description, NpgsqlDbType.Text, ct);
            await WriteNullableAsync(copy, j.SalaryMin, NpgsqlDbType.Numeric, ct);
            await WriteNullableAsync(copy, j.SalaryMax, NpgsqlDbType.Numeric, ct);
            await WriteNullableAsync(copy, j.SalaryCurrency, NpgsqlDbType.Text, ct);
            await WriteNullableAsync(copy, j.SalaryInterval, NpgsqlDbType.Text, ct);
            await WriteNullableAsync(copy, j.SalaryRangePlausible, NpgsqlDbType.Boolean, ct);
            await WriteNullableAsync(copy, j.PostedAt?.UtcDateTime, NpgsqlDbType.TimestampTz, ct);
            await copy.WriteAsync(j.FirstSeenAt.UtcDateTime, NpgsqlDbType.TimestampTz, ct);
            await copy.WriteAsync(j.LastSeenAt.UtcDateTime, NpgsqlDbType.TimestampTz, ct);
            await copy.WriteAsync(j.Skills.ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Text, ct);
        }
        await copy.CompleteAsync(ct);
    }

    /// <summary>What a posting says. A change here is an update; only then is the search vector recomputed.</summary>
    private static readonly string[] ContentColumns =
    [
        "source", "board_token", "title", "company", "location", "is_remote", "role", "level", "apply_url",
        "description", "salary_min", "salary_max", "salary_currency", "salary_interval", "salary_range_plausible",
        "posted_at", "first_seen_at",
    ];

    /// <summary>
    /// Insert new postings and rewrite changed ones, then mark every posting in the snapshot as seen.
    /// <para>
    /// Two statements on purpose. <c>last_seen_at</c> and the snapshot day change for every open posting every
    /// night; folding them into the content upsert rewrote all 9,047 rows and recomputed their full-text vectors
    /// (about 12 s, close to the 30 s command timeout). Now only new or changed postings reach the
    /// <c>INSERT</c>, and the nightly "seen" update touches no text.
    /// </para>
    /// </summary>
    private static async Task<(int Inserted, int Updated)> UpsertJobsAsync(NpgsqlConnection conn, DateOnly day,
        CancellationToken ct)
    {
        string List(string prefix) => string.Join(", ", ContentColumns.Select(c => prefix + c));
        const string textChanged = "(j.title, j.company, j.description) IS DISTINCT FROM (s.title, s.company, s.description)";
        var sql = $"""
            INSERT INTO jobs (gold_job_id, {List("")}, last_seen_at, last_snapshot_date, is_active, search_vector)
            SELECT s.gold_job_id, {List("s.")}, s.last_seen_at, @day, true,
                   CASE WHEN j.id IS NULL OR {textChanged} THEN {RadarDbContext.SearchVectorSql("s.")} END
            FROM stage_jobs s
            LEFT JOIN jobs j ON j.gold_job_id = s.gold_job_id
            WHERE j.id IS NULL OR ({List("j.")}) IS DISTINCT FROM ({List("s.")})
            ON CONFLICT (gold_job_id) DO UPDATE SET
              {string.Join(", ", ContentColumns.Select(c => $"{c} = excluded.{c}"))},
              last_seen_at = excluded.last_seen_at,
              last_snapshot_date = excluded.last_snapshot_date,
              is_active = true,
              search_vector = coalesce(excluded.search_vector, jobs.search_vector)
              -- The vector is replaced in WriteEmbeddingsAsync when its text hash changes; until then the
              -- previous one stays (closer than none).
            RETURNING (xmax = 0) AS inserted
            """;
        int inserted = 0, updated = 0;
        await using (var cmd = new NpgsqlCommand(sql, conn))
        {
            cmd.Parameters.AddWithValue("day", day);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                if (reader.GetBoolean(0)) inserted++; else updated++;
        }

        await ExecAsync(conn, """
            UPDATE jobs j SET last_seen_at = s.last_seen_at, last_snapshot_date = @day, is_active = true
            FROM stage_jobs s
            WHERE j.gold_job_id = s.gold_job_id
              AND (j.last_seen_at, j.last_snapshot_date, j.is_active) IS DISTINCT FROM (s.last_seen_at, @day, true)
            """, ct, ("day", day));
        return (inserted, updated);
    }

    private static async Task<int> ReplaceJobSkillsAsync(NpgsqlConnection conn, CancellationToken ct)
    {
        await ExecAsync(conn, """
            DELETE FROM job_skills js USING jobs j, stage_jobs s
            WHERE js.job_id = j.id AND j.gold_job_id = s.gold_job_id
            """, ct);
        return await ExecAsync(conn, """
            INSERT INTO job_skills (job_id, skill_id)
            SELECT DISTINCT j.id, k.id
            FROM stage_jobs s
            JOIN jobs j ON j.gold_job_id = s.gold_job_id
            CROSS JOIN LATERAL unnest(s.skills) AS u(skill)
            JOIN skills k ON k.name = u.skill
            """, ct);
    }

    private static async Task<int> ReplaceTrendsAsync(NpgsqlConnection conn, IReadOnlyList<GoldSkillDemand> rows,
        CancellationToken ct)
    {
        var days = rows.Select(r => r.SnapshotDate).Distinct().ToArray();
        await ExecAsync(conn, "DELETE FROM trend_snapshots WHERE snapshot_date = ANY(@days)", ct, ("days", days));
        return await ExecAsync(conn, """
            INSERT INTO trend_snapshots (snapshot_date, role, skill_id, skill_rank, job_count, company_count,
                                         posting_total, share_pct)
            SELECT t.day, t.role, k.id, t.rank, t.jobs, t.companies, t.total, t.share
            FROM unnest(@day, @role, @skill, @rank, @jobs, @companies, @total, @share)
                 AS t(day, role, skill, rank, jobs, companies, total, share)
            JOIN skills k ON k.name = t.skill
            """, ct,
            ("day", rows.Select(r => r.SnapshotDate).ToArray()), ("role", rows.Select(r => r.Role).ToArray()),
            ("skill", rows.Select(r => r.Skill).ToArray()), ("rank", rows.Select(r => r.SkillRank).ToArray()),
            ("jobs", rows.Select(r => r.JobCount).ToArray()), ("companies", rows.Select(r => r.CompanyCount).ToArray()),
            ("total", rows.Select(r => r.PostingTotal).ToArray()), ("share", rows.Select(r => r.SharePct).ToArray()));
    }

    private static async Task<int> ReplaceRoleDemandAsync(NpgsqlConnection conn, IReadOnlyList<GoldRoleDemand> rows,
        CancellationToken ct)
    {
        var days = rows.Select(r => r.SnapshotDate).Distinct().ToArray();
        await ExecAsync(conn, "DELETE FROM role_demands WHERE snapshot_date = ANY(@days)", ct, ("days", days));
        return await ExecAsync(conn, """
            INSERT INTO role_demands (snapshot_date, role, job_count)
            SELECT * FROM unnest(@day, @role, @jobs)
            """, ct, ("day", rows.Select(r => r.SnapshotDate).ToArray()), ("role", rows.Select(r => r.Role).ToArray()),
            ("jobs", rows.Select(r => r.JobCount).ToArray()));
    }

    private static Task WriteNullableAsync<T>(NpgsqlBinaryImporter copy, T? value, NpgsqlDbType type,
        CancellationToken ct) =>
        value is null ? copy.WriteNullAsync(ct) : copy.WriteAsync(value, type, ct);

    private static async Task<int> ExecAsync(NpgsqlConnection conn, string sql, CancellationToken ct,
        params (string Name, object? Value)[] parameters)
    {
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var (name, value) in parameters)
            cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return await cmd.ExecuteNonQueryAsync(ct);
    }
}

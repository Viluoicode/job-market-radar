using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using Radar.Domain;
using Radar.Infrastructure;

namespace Radar.Loader;

public sealed record LoadResult(bool Skipped, string Reason, int Inserted, int Updated, int Unchanged, int Deactivated,
    int JobSkills, int TrendRows, int RoleRows);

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

    public async Task<LoadResult> LoadAsync(GoldSnapshot gold, bool force, CancellationToken ct)
    {
        var p = gold.Publication;
        if (await SkipReasonAsync(p, force, ct) is { } reason)
            return new LoadResult(true, reason, 0, 0, 0, 0, 0, 0, 0);

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var conn = (NpgsqlConnection)db.Database.GetDbConnection();

        await UpsertSkillsAsync(conn, gold, ct);
        await CopyJobsAsync(conn, gold.Jobs, ct);
        var (inserted, updated) = await UpsertJobsAsync(conn, p.SnapshotDate, ct);
        var deactivated = await ExecAsync(conn,
            "UPDATE jobs SET is_active = false WHERE is_active AND last_snapshot_date < @day",
            ct, ("day", p.SnapshotDate));
        var jobSkills = await ReplaceJobSkillsAsync(conn, ct);
        var trendRows = await ReplaceTrendsAsync(conn, gold.SkillDemand, ct);
        var roleRows = await ReplaceRoleDemandAsync(conn, gold.RoleDemand, ct);

        var result = new LoadResult(false, "loaded", inserted, updated, gold.Jobs.Count - inserted - updated,
            deactivated, jobSkills, trendRows, roleRows);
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

    private static async Task UpsertSkillsAsync(NpgsqlConnection conn, GoldSnapshot gold, CancellationToken ct)
    {
        var categories = gold.SkillDemand.GroupBy(s => s.Skill).ToDictionary(g => g.Key, g => g.First().Category);
        foreach (var name in gold.Jobs.SelectMany(j => j.Skills))
            categories.TryAdd(name, "other");
        await ExecAsync(conn, """
            INSERT INTO skills (name, category) SELECT * FROM unnest(@names, @cats)
            ON CONFLICT (name) DO UPDATE SET category = excluded.category
              WHERE skills.category IS DISTINCT FROM excluded.category
            """, ct, ("names", categories.Keys.ToArray()), ("cats", categories.Values.ToArray()));
    }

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
              search_vector = coalesce(excluded.search_vector, jobs.search_vector),
              -- A changed description must be embedded again (Sprint 3).
              embedding = CASE WHEN jobs.description IS DISTINCT FROM excluded.description
                               THEN NULL ELSE jobs.embedding END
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

namespace Radar.Loader;

/// <summary>Athena queries, each pinned to the Iceberg snapshot the completion marker names.</summary>
public static class GoldSql
{
    public static string Jobs(GoldPublication p) => $"""
        SELECT f.job_id, f.source, f.board_token, f.company, f.title, f.location, f.is_remote, f.apply_url,
               to_iso8601(f.posted_at) AS posted_at, to_iso8601(f.first_seen_at) AS first_seen_at,
               to_iso8601(f.last_seen_at) AS last_seen_at,
               d.role, d.description, array_join(d.skills, '|') AS skills,
               d.salary_min, d.salary_max, d.salary_currency, d.salary_interval, d.salary_range_plausible
        FROM fact_job_posting FOR VERSION AS OF {p.Version("fact_job_posting")} f
        JOIN job_detail FOR VERSION AS OF {p.Version("job_detail")} d
          ON d.job_id = f.job_id AND d.snapshot_date = f.snapshot_date
        WHERE f.snapshot_date = DATE '{p.SnapshotDate:yyyy-MM-dd}'
        """;

    /// <summary>Every day the pinned version holds, so trends survive a fresh database.</summary>
    public static string SkillDemand(GoldPublication p) => $"""
        SELECT CAST(snapshot_date AS varchar) AS snapshot_date, role, skill, category, skill_rank,
               job_count, company_count, posting_total, share_pct
        FROM skill_demand FOR VERSION AS OF {p.Version("skill_demand")}
        WHERE snapshot_date <= DATE '{p.SnapshotDate:yyyy-MM-dd}'
        """;

    /// <summary>The regexes this run matched skills with (one row per skill).</summary>
    public static string SkillDictionary(GoldPublication p) => $"""
        SELECT skill, category, pattern
        FROM skill_dictionary FOR VERSION AS OF {p.Version("skill_dictionary")}
        WHERE snapshot_date = DATE '{p.SnapshotDate:yyyy-MM-dd}'
        """;

    public static string RoleDemand(GoldPublication p) => $"""
        SELECT CAST(snapshot_date AS varchar) AS snapshot_date, role, job_count
        FROM demand_by_role FOR VERSION AS OF {p.Version("demand_by_role")}
        WHERE snapshot_date <= DATE '{p.SnapshotDate:yyyy-MM-dd}'
        """;
}

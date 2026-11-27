using Microsoft.EntityFrameworkCore;
using Radar.Infrastructure;

namespace Radar.Api.Services;

public sealed record SalaryByLevel(string Level, int Postings, decimal? P25, decimal? Median, decimal? P75);

public sealed record SalaryCoverage(int ActivePostings, int WithSalary, int Used, decimal UsedPct);

public sealed record SalaryResponse(string? Role, string Currency, string Interval, SalaryCoverage Coverage,
    IReadOnlyList<SalaryByLevel> Levels, string Note);

/// <summary>Published annual pay by title level, from active postings that state it in one currency.</summary>
public sealed class SalaryService(RadarDbContext db)
{
    /// <summary>Below this many postings a level shows its count but no percentiles.</summary>
    public const int MinSample = 5;

    public const string Note = "Midpoint of the published range, per year, plausible ranges only. Only employers that " +
                               "publish pay are included (mostly large US tech companies), so this is not a market rate.";

    private sealed record Row(string Level, int Postings, decimal? P25, decimal? Median, decimal? P75);

    private sealed record CoverageRow(int Active, int WithSalary, int Used);

    public async Task<SalaryResponse> GetAsync(string? role, string currency, CancellationToken ct)
    {
        const string interval = "year";
        // Column aliases are snake_case: the naming convention maps Row and CoverageRow properties that way.
        var coverage = await db.Database.SqlQuery<CoverageRow>($"""
            SELECT count(*)::int AS active,
                   count(*) FILTER (WHERE salary_min IS NOT NULL)::int AS with_salary,
                   count(*) FILTER (WHERE salary_currency = {currency} AND salary_interval = {interval}
                                    AND salary_range_plausible)::int AS used
            FROM jobs WHERE is_active AND ({role}::text IS NULL OR role = {role})
            """).SingleAsync(ct);
        var rows = await db.Database.SqlQuery<Row>($"""
            SELECT level, count(*)::int AS postings,
                   percentile_cont(0.25) WITHIN GROUP (ORDER BY (salary_min + salary_max) / 2)::numeric AS p25,
                   percentile_cont(0.5)  WITHIN GROUP (ORDER BY (salary_min + salary_max) / 2)::numeric AS median,
                   percentile_cont(0.75) WITHIN GROUP (ORDER BY (salary_min + salary_max) / 2)::numeric AS p75
            FROM jobs
            WHERE is_active AND ({role}::text IS NULL OR role = {role})
              AND salary_currency = {currency} AND salary_interval = {interval} AND salary_range_plausible
            GROUP BY level
            """).ToListAsync(ct);

        var levels = rows
            .OrderBy(r => Enum.TryParse<Domain.JobLevel>(r.Level, out var l) ? (int)l : 99)
            .Select(r => r.Postings < MinSample
                ? new SalaryByLevel(r.Level, r.Postings, null, null, null)
                : new SalaryByLevel(r.Level, r.Postings, Round(r.P25), Round(r.Median), Round(r.P75)))
            .ToList();
        var pct = coverage.Active == 0 ? 0 : Math.Round(100m * coverage.Used / coverage.Active, 1);
        return new SalaryResponse(role, currency, interval,
            new SalaryCoverage(coverage.Active, coverage.WithSalary, coverage.Used, pct), levels, Note);
    }

    private static decimal? Round(decimal? value) => value is null ? null : Math.Round(value.Value / 500m) * 500m;
}

using Microsoft.EntityFrameworkCore;
using Radar.Infrastructure;

namespace Radar.Api.Services;

public sealed record WeeklyPoint(DateOnly WeekStart, decimal Value);

public sealed record SkillTrend(int Rank, string Skill, string Category, int JobCount, int CompanyCount,
    decimal SharePct, IReadOnlyList<WeeklyPoint> Weekly);

public sealed record TrendsResponse(string? Role, DateOnly? SnapshotDate, int PostingTotal, int Weeks,
    IReadOnlyList<SkillTrend> Skills, IReadOnlyList<WeeklyPoint> PostingsPerWeek, string Note);

/// <summary>Top skills of the latest loaded day, with each skill's weekly average share.</summary>
public sealed class TrendService(RadarDbContext db)
{
    public const string Note = "Share of postings in the configured job-board sample that name the skill. " +
                               "Not the whole labour market; a skill in an employer's standard text counts.";

    public async Task<TrendsResponse> GetAsync(string? role, int weeks, int top, CancellationToken ct)
    {
        var scope = db.TrendSnapshots.Where(t => t.Role == role);
        var latest = await scope.MaxAsync(t => (DateOnly?)t.SnapshotDate, ct);
        if (latest is null) return new TrendsResponse(role, null, 0, weeks, [], [], Note);

        var current = await scope.Where(t => t.SnapshotDate == latest && t.SkillRank <= top)
            .OrderBy(t => t.SkillRank)
            .Select(t => new { t.SkillId, t.SkillRank, t.Skill.Name, t.Skill.Category, t.JobCount, t.CompanyCount,
                               t.SharePct, t.PostingTotal })
            .ToListAsync(ct);
        var from = latest.Value.AddDays(-7 * weeks + 1);
        var ids = current.Select(c => c.SkillId).ToList();
        var history = await scope.Where(t => t.SnapshotDate >= from && ids.Contains(t.SkillId))
            .Select(t => new { t.SkillId, t.SnapshotDate, t.SharePct })
            .ToListAsync(ct);
        var totals = await scope.Where(t => t.SnapshotDate >= from)
            .GroupBy(t => t.SnapshotDate)
            .Select(g => new { Day = g.Key, Total = g.Max(t => t.PostingTotal) })
            .ToListAsync(ct);

        var skills = current.Select(c => new SkillTrend(c.SkillRank, c.Name, c.Category, c.JobCount, c.CompanyCount,
            c.SharePct, Weekly(history.Where(h => h.SkillId == c.SkillId).Select(h => (h.SnapshotDate, h.SharePct))))).ToList();
        var volume = Weekly(totals.Select(t => (t.Day, (decimal)t.Total)));
        return new TrendsResponse(role, latest, current.FirstOrDefault()?.PostingTotal ?? 0, weeks, skills, volume, Note);
    }

    /// <summary>Average of the daily values per ISO week (Monday start), oldest first.</summary>
    public static IReadOnlyList<WeeklyPoint> Weekly(IEnumerable<(DateOnly Day, decimal Value)> daily) =>
        daily.GroupBy(d => WeekStart(d.Day))
            .OrderBy(g => g.Key)
            .Select(g => new WeeklyPoint(g.Key, Math.Round(g.Average(d => d.Value), 1)))
            .ToList();

    public static DateOnly WeekStart(DateOnly day) => day.AddDays(-(((int)day.DayOfWeek + 6) % 7));
}

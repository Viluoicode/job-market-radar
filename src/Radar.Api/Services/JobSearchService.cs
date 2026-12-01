using Microsoft.EntityFrameworkCore;
using NpgsqlTypes;
using Radar.Domain;
using Radar.Infrastructure;

namespace Radar.Api.Services;

public sealed record JobQuery(string? Q, string? Role, bool? Remote, JobLevel? Level, string? Skill, int Page, int PageSize);

public sealed record JobItem(long Id, string Title, string? Company, string? Location, bool? IsRemote, string? Role,
    JobLevel Level, IReadOnlyList<string> Skills, decimal? SalaryMin, decimal? SalaryMax, string? SalaryCurrency,
    string? SalaryInterval, string? ApplyUrl, string Source, DateTimeOffset LastSeenAt, string Excerpt);

public sealed record JobPage(int Page, int PageSize, int Total, IReadOnlyList<JobItem> Items);

/// <summary>Active postings, filtered and ranked by Postgres full-text search (title first, then
/// company, then description). Sprint 3 adds vector search beside it.</summary>
public sealed class JobSearchService(RadarDbContext db)
{
    public const int MaxPageSize = 50;
    private const int ExcerptLength = 280;

    public async Task<JobPage> SearchAsync(JobQuery query, CancellationToken ct)
    {
        var jobs = db.Jobs.AsNoTracking().Where(j => j.IsActive);
        if (query.Role is not null) jobs = jobs.Where(j => j.Role == query.Role);
        if (query.Remote is not null) jobs = jobs.Where(j => j.IsRemote == query.Remote);
        if (query.Level is not null) jobs = jobs.Where(j => j.Level == query.Level);
        if (!string.IsNullOrWhiteSpace(query.Skill))
            jobs = jobs.Where(j => j.Skills.Any(s => s.Skill.Name.ToLower() == query.Skill.ToLower()));

        IOrderedQueryable<Job> ordered;
        if (string.IsNullOrWhiteSpace(query.Q))
        {
            ordered = jobs.OrderByDescending(j => j.LastSeenAt).ThenBy(j => j.Id);
        }
        else
        {
            // websearch_to_tsquery must stay inside each lambda: a tsquery held in a C# variable would be
            // evaluated on the client, which EF cannot do.
            var q = query.Q;
            jobs = jobs.Where(j => EF.Property<NpgsqlTsVector>(j, RadarDbContext.SearchVector)
                .Matches(EF.Functions.WebSearchToTsQuery("english", q)));
            ordered = jobs.OrderByDescending(j => EF.Property<NpgsqlTsVector>(j, RadarDbContext.SearchVector)
                    .Rank(EF.Functions.WebSearchToTsQuery("english", q)))
                .ThenByDescending(j => j.LastSeenAt).ThenBy(j => j.Id);
        }

        var total = await jobs.CountAsync(ct);
        // The page's ids first. In one query Postgres cut the excerpt of every match before sorting, so it unpacked
        // every description to show 20: 8 s when they were not in memory (1 Dec 2026).
        var ids = await ordered.Skip((query.Page - 1) * query.PageSize).Take(query.PageSize)
            .Select(j => j.Id).ToListAsync(ct);
        var found = await db.Jobs.AsNoTracking().Where(j => ids.Contains(j.Id))
            .Select(j => new
            {
                j.Id, j.Title, j.Company, j.Location, j.IsRemote, j.Role, j.Level,
                Skills = j.Skills.Select(s => s.Skill.Name).OrderBy(n => n).ToList(),
                j.SalaryMin, j.SalaryMax, j.SalaryCurrency, j.SalaryInterval, j.ApplyUrl, j.Source, j.LastSeenAt,
                Excerpt = j.Description == null ? "" : j.Description.Substring(0, ExcerptLength),
            })
            .ToListAsync(ct);
        var items = found.OrderBy(j => ids.IndexOf(j.Id));
        return new JobPage(query.Page, query.PageSize, total, items.Select(j => new JobItem(j.Id, j.Title, j.Company,
            j.Location, j.IsRemote, j.Role, j.Level, j.Skills, j.SalaryMin, j.SalaryMax, j.SalaryCurrency,
            j.SalaryInterval, j.ApplyUrl, j.Source, j.LastSeenAt, j.Excerpt)).ToList());
    }
}

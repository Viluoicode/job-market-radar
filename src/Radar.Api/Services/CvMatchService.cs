using Microsoft.EntityFrameworkCore;
using Pgvector;
using Radar.Domain;
using Radar.Infrastructure;

namespace Radar.Api.Services;

/// <summary>What moves a posting up or down. Level and country come from the CV or the visitor; years only from
/// the visitor, because reading them is not reliable (docs/cv-reading.md).</summary>
public sealed record CvPreferences(JobLevel Level = JobLevel.NotStated, double? Years = null, string? Country = null);

/// <summary>What the CV function sends to the database side: the CV's skills and its vector. Without
/// <paramref name="Skills"/> they are read from the text.</summary>
public sealed record CvMatchRequest(string Text, float[] Vector, bool? Remote = null,
    IReadOnlyList<string>? Skills = null, CvPreferences? Prefer = null);

/// <param name="SameTitle">Further candidates with the same company and title (usually other locations), shown
/// once.</param>
public sealed record MatchedJob(long Id, string Title, string? Company, string? Location, bool? IsRemote, string? Role,
    JobLevel Level, string? ApplyUrl, string Source, decimal? SalaryMin, decimal? SalaryMax, string? SalaryCurrency,
    string? SalaryInterval, IReadOnlyList<string> MatchedSkills, IReadOnlyList<string> MissingSkills, int? VectorRank,
    int? KeywordRank, double Score, int SameTitle);

/// <summary>A skill the CV does not name, and in how many of the matched postings it is asked for.</summary>
public sealed record SkillGap(string Skill, int Jobs);

public sealed record CvMatchResponse(IReadOnlyList<string> CvSkills, IReadOnlyList<MatchedJob> Jobs,
    IReadOnlyList<SkillGap> Missing, int ActiveJobs, int JobsWithVectors)
{
    /// <summary>What the CV function read; null on the database side.</summary>
    public CvProfile? Profile { get; init; }
    public CvPreferences? Applied { get; init; }
    public IReadOnlyList<string>? Countries { get; init; }
}

/// <summary>
/// Ranks active postings for a CV with two lists merged by Reciprocal Rank Fusion (k = 60):
/// <list type="bullet">
/// <item>meaning: the 50 nearest posting vectors (cosine, HNSW index);</item>
/// <item>skills: the 50 best full-text matches for the CV's dictionary skills.</item>
/// </list>
/// Then compares each posting's skills with the CV's. See ADR 003.
/// </summary>
public sealed class CvMatchService(RadarDbContext db, SkillDictionary dictionary)
{
    public const int Candidates = 50;
    public const int Results = 10;
    public const int RrfK = 60;

    /// <summary>The dictionary skills a CV names.</summary>
    public async Task<IReadOnlyList<string>> SkillsAsync(string text, CancellationToken ct) =>
        (await dictionary.GetAsync(ct)).Find(null, text);

    public async Task<CvMatchResponse> MatchAsync(CvMatchRequest request, CancellationToken ct)
    {
        if (request.Vector.Length != RadarDbContext.EmbeddingDimensions)
            throw new ArgumentException($"The vector must have {RadarDbContext.EmbeddingDimensions} dimensions.");
        var cvSkills = request.Skills ?? await SkillsAsync(request.Text, ct);

        var (byMeaning, bySkills) = await CandidatesAsync(request, cvSkills, ct);
        var score = new Dictionary<long, double>();
        foreach (var list in new[] { byMeaning, bySkills })
            for (var i = 0; i < list.Count; i++)
                score[list[i]] = score.GetValueOrDefault(list[i]) + 1.0 / (RrfK + i + 1);
        var ids = score.Keys.ToList();
        var jobs = await db.Jobs.AsNoTracking().Where(j => ids.Contains(j.Id))
            .Select(j => new
            {
                j.Id, j.Title, j.Company, j.Location, j.IsRemote, j.Role, j.Level, j.ApplyUrl, j.Source,
                j.SalaryMin, j.SalaryMax, j.SalaryCurrency, j.SalaryInterval,
                Skills = j.Skills.Select(s => s.Skill.Name).ToList(),
            })
            .ToDictionaryAsync(j => j.Id, ct);

        var prefer = request.Prefer ?? new CvPreferences();
        var ranked = score.Where(s => jobs.ContainsKey(s.Key))
            .Select(s => new KeyValuePair<long, double>(s.Key,
                s.Value * CvFit.Factor(prefer, jobs[s.Key].Level, jobs[s.Key].Location)))
            .OrderByDescending(s => s.Value).ThenBy(s => s.Key).ToList();

        // One employer often lists a job once per city: those postings would fill the list (four of ten for a
        // data-engineer CV, 29 Nov 2026) and count their missing skills again.
        var groups = ranked
            .GroupBy(t => (jobs[t.Key].Company?.Trim().ToLowerInvariant(), jobs[t.Key].Title.Trim().ToLowerInvariant()))
            .Take(Results);
        var have = cvSkills.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var matched = groups.Select(g =>
        {
            var t = g.First();
            var j = jobs[t.Key];
            var skills = j.Skills.Order(StringComparer.Ordinal).ToList();
            return new MatchedJob(j.Id, j.Title, j.Company, j.Location, j.IsRemote, j.Role, j.Level, j.ApplyUrl,
                j.Source, j.SalaryMin, j.SalaryMax, j.SalaryCurrency, j.SalaryInterval,
                skills.Where(have.Contains).ToList(), skills.Where(s => !have.Contains(s)).ToList(),
                Rank(byMeaning, t.Key), Rank(bySkills, t.Key), Math.Round(t.Value, 5), g.Count() - 1);
        }).ToList();

        var missing = matched.SelectMany(m => m.MissingSkills).GroupBy(s => s)
            .Select(g => new SkillGap(g.Key, g.Count()))
            .OrderByDescending(g => g.Jobs).ThenBy(g => g.Skill, StringComparer.Ordinal).Take(8).ToList();

        var active = await db.Jobs.CountAsync(j => j.IsActive, ct);
        var withVectors = await db.Jobs.CountAsync(j => j.IsActive && j.Embedding != null, ct);
        return new CvMatchResponse(cvSkills, matched, missing, active, withVectors);
    }

    private static int? Rank(List<long> list, long id) => list.IndexOf(id) is >= 0 and var i ? i + 1 : null;

    private async Task<(List<long> ByMeaning, List<long> BySkills)> CandidatesAsync(CvMatchRequest request,
        IReadOnlyList<string> cvSkills, CancellationToken ct)
    {
        var vector = new Vector(request.Vector);
        // Remote filter as a literal: a NULL parameter has no type Postgres could infer.
        var remote = request.Remote switch { true => "AND is_remote", false => "AND is_remote = false", null => "" };
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // The HNSW index filters after its scan: search wider than the 40 candidates it visits by default, and,
        // from pgvector 0.8, keep scanning while the WHERE removes some.
        await db.Database.ExecuteSqlRawAsync("SET LOCAL hnsw.ef_search = 200", ct);
        if (await IterativeScanAsync(ct))
            await db.Database.ExecuteSqlRawAsync("SET LOCAL hnsw.iterative_scan = strict_order", ct);
        // Only constants are spliced into the SQL (the remote filter above, the limit); values are parameters.
        var meaningSql = $"""
            SELECT id AS "Value" FROM jobs
            WHERE is_active AND embedding IS NOT NULL {remote}
            ORDER BY embedding <=> @vector
            LIMIT {Candidates}
            """;
        var byMeaning = await db.Database.SqlQueryRaw<long>(meaningSql, new Npgsql.NpgsqlParameter("vector", vector))
            .ToListAsync(ct);

        var bySkills = new List<long>();
        if (cvSkills.Count > 0)
        {
            // Common skills match a third of the postings, and the planner then scans the table, unpacking every
            // posting's search vector (44,500 pages) instead of only the matching ones through the GIN index
            // (13,000). In memory both are quick; from disk the scan took 3.9 s. Same rows, same order.
            await db.Database.ExecuteSqlRawAsync("SET LOCAL enable_seqscan = off", ct);
            // Each skill as a quoted phrase, any of them: postings naming more of them rank higher.
            var query = string.Join(" or ", cvSkills.Select(s => $"\"{s.Replace("\"", "")}\""));
            var skillsSql = $"""
                SELECT id AS "Value" FROM jobs, websearch_to_tsquery('english', @query) q
                WHERE is_active AND search_vector @@ q {remote}
                ORDER BY ts_rank(search_vector, q) DESC, last_seen_at DESC, id
                LIMIT {Candidates}
                """;
            bySkills = await db.Database.SqlQueryRaw<long>(skillsSql, new Npgsql.NpgsqlParameter("query", query))
                .ToListAsync(ct);
        }
        await tx.CommitAsync(ct);
        return (byMeaning, bySkills);
    }

    private static bool? _iterativeScan;

    private async Task<bool> IterativeScanAsync(CancellationToken ct)
    {
        if (_iterativeScan is { } known) return known;
        var version = (await db.Database.SqlQueryRaw<string>(
            "SELECT extversion AS \"Value\" FROM pg_extension WHERE extname = 'vector'").ToListAsync(ct)).SingleOrDefault();
        _iterativeScan = Version.TryParse(version, out var v) && v >= new Version(0, 8);
        return _iterativeScan.Value;
    }
}

/// <summary>
/// How a posting's level and place change its score. Nothing is excluded: a posting too high or too low counts 0.6,
/// one at the same level 1.2, one in the person's country 1.15. A posting or CV without a level is left alone.
/// </summary>
public static class CvFit
{
    private static double? Rank(JobLevel level) => level switch
    {
        JobLevel.Intern => 0, JobLevel.Junior => 1, JobLevel.Senior => 3, JobLevel.StaffPlus or JobLevel.Lead => 4,
        _ => null,
    };

    /// <summary>The level where postings name one, for people who gave years but no level.</summary>
    private static double? Rank(double? years) => years switch
    {
        null => null, < 0.5 => 0, < 2 => 1, < 5 => 2, < 8 => 3, _ => 4,
    };

    public static double Factor(CvPreferences prefer, JobLevel job, string? location)
    {
        var factor = 1.0;
        // Years the visitor typed are the better statement than a title word.
        if ((Rank(prefer.Years) ?? Rank(prefer.Level)) is { } person && Rank(job) is { } posting)
            factor *= Math.Abs(person - posting) switch { 0 => 1.2, >= 2 => 0.6, _ => 1 };
        if (prefer.Country is { } country && CvProfileReader.IsIn(location, country)) factor *= 1.15;
        return factor;
    }
}

/// <summary>The pipeline's skill regexes from the database, compiled once per loaded run.</summary>
public sealed class SkillDictionary(RadarDbContext db)
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static (string Run, SkillMatcher Matcher)? _cached;

    public async Task<SkillMatcher> GetAsync(CancellationToken ct)
    {
        var run = await db.LoadRuns.OrderByDescending(r => r.LoadedAt).Select(r => r.PipelineRunId)
            .FirstOrDefaultAsync(ct) ?? "empty";
        if (_cached is { } c && c.Run == run) return c.Matcher;
        await Gate.WaitAsync(ct);
        try
        {
            if (_cached is { } again && again.Run == run) return again.Matcher;
            var skills = await db.Skills.AsNoTracking().Where(s => s.Pattern != null)
                .Select(s => new SkillDefinition(s.Name, s.Category, s.Pattern!)).ToListAsync(ct);
            var matcher = new SkillMatcher(skills);
            _cached = (run, matcher);
            return matcher;
        }
        finally
        {
            Gate.Release();
        }
    }
}

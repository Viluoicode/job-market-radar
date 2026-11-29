using System.Globalization;
using Radar.Domain;

namespace Radar.Loader;

/// <summary>Rows of an Athena result: column names plus text values (null = SQL NULL).</summary>
public sealed record QueryResult(IReadOnlyList<string> Columns, IReadOnlyList<string?[]> Rows)
{
    public IEnumerable<Row> Records()
    {
        var index = Columns.Select((c, i) => (c, i)).ToDictionary(x => x.c, x => x.i, StringComparer.OrdinalIgnoreCase);
        return Rows.Select(values => new Row(index, values));
    }
}

public readonly struct Row(IReadOnlyDictionary<string, int> index, string?[] values)
{
    public string? Text(string column) => values[index[column]] is { Length: > 0 } v ? v : null;
    public string Required(string column) => Text(column) ?? throw new FormatException($"{column} is empty");
    public bool? Bool(string column) => Text(column) is { } v ? bool.Parse(v) : null;
    public int Int(string column) => int.Parse(Required(column), CultureInfo.InvariantCulture);
    public decimal? Decimal(string column) =>
        Text(column) is { } v ? decimal.Parse(v, NumberStyles.Float, CultureInfo.InvariantCulture) : null;
    public DateTimeOffset? Timestamp(string column) =>
        Text(column) is { } v ? DateTimeOffset.Parse(v, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal) : null;
    public DateOnly Date(string column) => DateOnly.ParseExact(Required(column), "yyyy-MM-dd", CultureInfo.InvariantCulture);
}

public sealed record GoldJob(string GoldJobId, string Source, string BoardToken, string Title, string? Company,
    string? Location, bool? IsRemote, string? ApplyUrl, DateTimeOffset? PostedAt, DateTimeOffset FirstSeenAt,
    DateTimeOffset LastSeenAt, string? Role, JobLevel Level, string? Description, IReadOnlyList<string> Skills,
    decimal? SalaryMin, decimal? SalaryMax, string? SalaryCurrency, string? SalaryInterval, bool? SalaryRangePlausible)
{
    public static GoldJob From(Row r)
    {
        var title = r.Text("title") ?? "";
        return new(r.Required("job_id"), r.Required("source"), r.Text("board_token") ?? "", title, r.Text("company"),
            r.Text("location"), r.Bool("is_remote"), r.Text("apply_url"), r.Timestamp("posted_at"),
            r.Timestamp("first_seen_at") ?? throw new FormatException("first_seen_at is empty"),
            r.Timestamp("last_seen_at") ?? throw new FormatException("last_seen_at is empty"),
            r.Text("role"), JobLevels.FromTitle(title), r.Text("description"),
            (r.Text("skills") ?? "").Split('|', StringSplitOptions.RemoveEmptyEntries),
            r.Decimal("salary_min"), r.Decimal("salary_max"), r.Text("salary_currency"), r.Text("salary_interval"),
            r.Bool("salary_range_plausible"));
    }
}

public sealed record GoldSkillDemand(DateOnly SnapshotDate, string? Role, string Skill, string Category, int SkillRank,
    int JobCount, int CompanyCount, int PostingTotal, decimal SharePct)
{
    public static GoldSkillDemand From(Row r) => new(r.Date("snapshot_date"), r.Text("role"), r.Required("skill"),
        r.Text("category") ?? "other", r.Int("skill_rank"), r.Int("job_count"), r.Int("company_count"),
        r.Int("posting_total"), r.Decimal("share_pct") ?? 0);
}

public sealed record GoldRoleDemand(DateOnly SnapshotDate, string Role, int JobCount)
{
    public static GoldRoleDemand From(Row r) => new(r.Date("snapshot_date"), r.Required("role"), r.Int("job_count"));
}

/// <summary>Gold <c>skill_dictionary</c>: a canonical skill and the regex the pipeline matched it with.</summary>
public sealed record GoldSkill(string Skill, string Category, string Pattern)
{
    public static GoldSkill From(Row r) => new(r.Required("skill"), r.Text("category") ?? "other", r.Required("pattern"));

    public SkillDefinition ToDefinition() => new(Skill, Category, Pattern);
}

/// <summary>Everything one load writes, read from one publication.</summary>
public sealed record GoldSnapshot(GoldPublication Publication, IReadOnlyList<GoldJob> Jobs,
    IReadOnlyList<GoldSkillDemand> SkillDemand, IReadOnlyList<GoldRoleDemand> RoleDemand,
    IReadOnlyList<GoldSkill> Dictionary)
{
    /// <summary>Order-independent hash of every value, to compare two ways of reading the same Gold.</summary>
    public string Fingerprint()
    {
        static string Line(object row) => row switch
        {
            GoldJob j => j with { Skills = [] } + "|" + string.Join(",", j.Skills),
            _ => row.ToString()!,
        };
        var lines = Jobs.Select(Line).Concat(SkillDemand.Select(Line)).Concat(RoleDemand.Select(Line))
            .Concat(Dictionary.Select(Line))
            .Order(StringComparer.Ordinal);
        var bytes = System.Text.Encoding.UTF8.GetBytes(string.Join("\n", lines));
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))[..16];
    }
}

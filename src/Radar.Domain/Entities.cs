using Pgvector;

namespace Radar.Domain;

/// <summary>One posting from the pipeline's Gold <c>fact_job_posting</c> + <c>job_detail</c>.</summary>
/// <remarks>
/// <see cref="GoldJobId"/> is the pipeline's job_id (a hash of source, board and source id), so a
/// reload updates the same row instead of inserting a duplicate.
/// </remarks>
public class Job
{
    public long Id { get; set; }
    public required string GoldJobId { get; set; }
    public required string Source { get; set; }
    public required string BoardToken { get; set; }
    public required string Title { get; set; }
    public string? Company { get; set; }
    public string? Location { get; set; }
    /// <summary>Tri-state as in Gold: true remote, false onsite or hybrid, null not stated.</summary>
    public bool? IsRemote { get; set; }
    /// <summary>Role family from the pipeline's title rules; null when none matched.</summary>
    public string? Role { get; set; }
    public JobLevel Level { get; set; }
    public string? ApplyUrl { get; set; }
    public string? Description { get; set; }
    public decimal? SalaryMin { get; set; }
    public decimal? SalaryMax { get; set; }
    public string? SalaryCurrency { get; set; }
    /// <summary>year, month, week, day, hour; null when the source did not state the period.</summary>
    public string? SalaryInterval { get; set; }
    public bool? SalaryRangePlausible { get; set; }
    public DateTimeOffset? PostedAt { get; set; }
    public DateTimeOffset FirstSeenAt { get; set; }
    public DateTimeOffset LastSeenAt { get; set; }
    /// <summary>Latest Gold snapshot that contained the posting.</summary>
    public DateOnly LastSnapshotDate { get; set; }
    /// <summary>True while the posting is in the most recently loaded snapshot.</summary>
    public bool IsActive { get; set; }
    /// <summary>Cohere Embed Multilingual v3 (Bedrock, 1024 dimensions) of the posting's embedding text,
    /// computed by the export step; null until the first export that embeds it.</summary>
    public Vector? Embedding { get; set; }
    /// <summary>Hash of the text <see cref="Embedding"/> was computed from: a new vector is written only when
    /// it differs.</summary>
    public string? EmbeddingHash { get; set; }

    public List<JobSkill> Skills { get; set; } = [];
}

public enum JobLevel
{
    NotStated = 0,
    Intern = 1,
    Junior = 2,
    Senior = 3,
    StaffPlus = 4,
    Lead = 5,
}

public class Skill
{
    public int Id { get; set; }
    /// <summary>Canonical name from the pipeline dictionary, e.g. "Python", ".NET".</summary>
    public required string Name { get; set; }
    public required string Category { get; set; }
    /// <summary>The pipeline's regex for the skill (Gold <c>skill_dictionary</c>); used to find skills in a CV.</summary>
    public string? Pattern { get; set; }
}

public class JobSkill
{
    public long JobId { get; set; }
    public int SkillId { get; set; }
    public Job Job { get; set; } = null!;
    public Skill Skill { get; set; } = null!;
}

/// <summary>Gold <c>skill_demand</c>: one day, one role scope (null = all postings), one skill.</summary>
public class TrendSnapshot
{
    public long Id { get; set; }
    public DateOnly SnapshotDate { get; set; }
    public string? Role { get; set; }
    public int SkillId { get; set; }
    public Skill Skill { get; set; } = null!;
    public int SkillRank { get; set; }
    public int JobCount { get; set; }
    public int CompanyCount { get; set; }
    public int PostingTotal { get; set; }
    public decimal SharePct { get; set; }
}

/// <summary>Gold <c>demand_by_role</c>: postings per role family per day.</summary>
public class RoleDemand
{
    public DateOnly SnapshotDate { get; set; }
    public required string Role { get; set; }
    public int JobCount { get; set; }
}

/// <summary>One Loader run, keyed by the pipeline run it loaded: a second load of the same run is skipped.</summary>
public class LoadRun
{
    public required string PipelineRunId { get; set; }
    public DateOnly SnapshotDate { get; set; }
    public required string FactSnapshotId { get; set; }
    public int JobsInserted { get; set; }
    public int JobsUpdated { get; set; }
    public int JobsUnchanged { get; set; }
    public int JobsDeactivated { get; set; }
    public int TrendRows { get; set; }
    public DateTimeOffset LoadedAt { get; set; }
}

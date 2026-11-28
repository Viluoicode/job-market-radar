using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Radar.Web.Services;

// Shapes of the Radar API responses (src/Radar.Api). Kept separate so the browser bundle does not carry
// EF Core or the API's dependencies.

public sealed record Health(string Status, string? LoadedRun, DateOnly? SnapshotDate, DateTimeOffset? LoadedAt,
    int ActiveJobs);

public sealed record WeeklyPoint(DateOnly WeekStart, decimal Value);

public sealed record SkillTrend(int Rank, string Skill, string Category, int JobCount, int CompanyCount,
    decimal SharePct, IReadOnlyList<WeeklyPoint> Weekly);

public sealed record Trends(string? Role, DateOnly? SnapshotDate, int PostingTotal, int Weeks,
    IReadOnlyList<SkillTrend> Skills, IReadOnlyList<WeeklyPoint> PostingsPerWeek, string Note);

public sealed record SalaryByLevel(string Level, int Postings, decimal? P25, decimal? Median, decimal? P75);

public sealed record SalaryCoverage(int ActivePostings, int WithSalary, int Used, decimal UsedPct);

public sealed record Salary(string? Role, string Currency, string Interval, SalaryCoverage Coverage,
    IReadOnlyList<SalaryByLevel> Levels, string Note);

public sealed record JobItem(long Id, string Title, string? Company, string? Location, bool? IsRemote, string? Role,
    string Level, IReadOnlyList<string> Skills, decimal? SalaryMin, decimal? SalaryMax, string? SalaryCurrency,
    string? SalaryInterval, string? ApplyUrl, string Source, DateTimeOffset LastSeenAt, string Excerpt);

public sealed record JobPage(int Page, int PageSize, int Total, IReadOnlyList<JobItem> Items);

public sealed record JobFilter(string? Q, string? Role, bool? Remote, string? Level, string? Skill, int Page);

/// <summary>Thin client for the Radar API. In production the API is on the same origin (CloudFront routes
/// /api/* to it); in development <c>ApiBase</c> points at the local API.</summary>
public sealed class RadarApi(HttpClient http)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    public Task<Health?> HealthAsync(CancellationToken ct) => http.GetFromJsonAsync<Health>("health", Json, ct);

    public Task<IReadOnlyList<string>?> RolesAsync(CancellationToken ct) =>
        http.GetFromJsonAsync<IReadOnlyList<string>>("api/roles", Json, ct);

    public Task<Trends?> TrendsAsync(string? role, CancellationToken ct) =>
        http.GetFromJsonAsync<Trends>($"api/trends?top=15&weeks=8{Param("role", role)}", Json, ct);

    public Task<Salary?> SalaryAsync(string? role, CancellationToken ct) =>
        http.GetFromJsonAsync<Salary>($"api/trends/salary?currency=USD{Param("role", role)}", Json, ct);

    public Task<JobPage?> JobsAsync(JobFilter f, CancellationToken ct) =>
        http.GetFromJsonAsync<JobPage>(
            $"api/jobs?page={f.Page}&pageSize=20{Param("q", f.Q)}{Param("role", f.Role)}" +
            $"{Param("remote", f.Remote?.ToString().ToLowerInvariant())}{Param("level", f.Level)}{Param("skill", f.Skill)}",
            Json, ct);

    private static string Param(string name, string? value) =>
        string.IsNullOrWhiteSpace(value) ? "" : $"&{name}={Uri.EscapeDataString(value.Trim())}";
}

using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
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

public sealed record CvJob(long Id, string Title, string? Company, string? Location, bool? IsRemote, string? Role,
    string Level, string? ApplyUrl, string Source, decimal? SalaryMin, decimal? SalaryMax, string? SalaryCurrency,
    string? SalaryInterval, IReadOnlyList<string> MatchedSkills, IReadOnlyList<string> MissingSkills,
    int SameTitle);

public sealed record CvGap(string Skill, int Jobs);

public sealed record CvProfile(double? Years, string? YearsFrom, string Level, string? Title, string? Country);

public sealed record CvPreferences(string Level, double? Years, string? Country);

public sealed record CvMatch(IReadOnlyList<string> CvSkills, IReadOnlyList<CvJob> Jobs, IReadOnlyList<CvGap> Missing,
    int ActiveJobs, int JobsWithVectors, CvProfile? Profile, CvPreferences? Applied, IReadOnlyList<string>? Countries);

/// <summary>What the visitor set; null leaves what was read from the CV.</summary>
public sealed record CvChoices(bool Remote = false, string? Level = null, double? Years = null, string? Country = null);

public sealed record Problem(string? Detail);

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

    /// <summary>Start the CV function while the visitor looks for a file. Its answer does not matter.</summary>
    public async Task WakeCvAsync()
    {
        try { using var response = await http.GetAsync("api/cv/status"); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { }
    }

    /// <summary>Upload a CV. Returns the match, or the reason the service gives for refusing it.</summary>
    public async Task<(CvMatch? Match, string? Error)> MatchCvAsync(byte[] pdf, CvChoices choices, CancellationToken ct)
    {
        var query = (choices.Remote ? "&remote=true" : "") + Param("level", choices.Level) +
                    Param("years", choices.Years?.ToString(System.Globalization.CultureInfo.InvariantCulture)) +
                    (choices.Country is null ? "" : $"&country={Uri.EscapeDataString(choices.Country)}");
        using var request = new HttpRequestMessage(HttpMethod.Post, $"api/cv/match?{query.TrimStart('&')}".TrimEnd('?'));
        request.Content = new ByteArrayContent(pdf);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        // CloudFront signs the request to the function and needs the body's hash from the sender.
        request.Headers.Add("x-amz-content-sha256", Convert.ToHexStringLower(SHA256.HashData(pdf)));
        using var response = await http.SendAsync(request, ct);
        if (response.IsSuccessStatusCode)
            return (await response.Content.ReadFromJsonAsync<CvMatch>(Json, ct), null);
        if (response.Content.Headers.ContentType?.MediaType == "application/problem+json" &&
            await response.Content.ReadFromJsonAsync<Problem>(Json, ct) is { Detail: { Length: > 0 } detail } &&
            (int)response.StatusCode is not 500)
            return (null, detail);
        return (null, "The matching service did not answer. Try again in a minute.");
    }

    private static string Param(string name, string? value) =>
        string.IsNullOrWhiteSpace(value) ? "" : $"&{name}={Uri.EscapeDataString(value.Trim())}";
}
